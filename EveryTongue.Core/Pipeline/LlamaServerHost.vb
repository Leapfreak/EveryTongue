Imports System.IO
Imports System.Net.Http
Imports System.Text.Json
Imports System.Threading
Imports EveryTongue.Services.Infrastructure

Namespace Pipeline
    ''' <summary>
    ''' Hosts a native llama-server.exe process (llama.cpp, Vulkan build) serving the
    ''' SalamandraTA GGUF model over local HTTP for SalamandraTranslationBackend.
    '''
    ''' DELIBERATELY self-contained rather than a refactor of PythonSidecarHost:
    ''' that host underpins the live-server, translate-server, MMS-TTS and QE
    ''' sidecars and is python-specific in three load-bearing ways (FindPython as
    ''' the unconditional FileName, the --port/--log-dir arg template, and the
    ''' rotating-python-logfile tail). Destabilising it to add one native server is
    ''' out of scope; if a THIRD process-host species ever appears, extract the
    ''' shared supervision core then (audit-clones note: shapes are shared by
    ''' design, blocks are not copied).
    '''
    ''' Behaviours copied from house patterns:
    '''   - both pipes drained line-by-line (Windows 4KB pipe deadlock rule)
    '''   - KillProcessOnPort before launch (PythonSidecarHost.StartProcess)
    '''   - health poll aborting early when the process exits (SttConcurrencyRunner)
    '''   - deliberate-stop vs crash classification + bounded restart
    '''   - PythonSidecarHost.GlobalShutdown respected (no resurrection at exit)
    '''   - warm-up at load (TranslationService.WarmUpModel), here in TWO shapes:
    '''     one short and one context-length generation, because the first LARGE
    '''     prompt pays a one-time Vulkan shader compile (~5s measured on Jezer)
    '''     that must never land on the first live contextful commit.
    '''   - the Vulkan device line is parsed and logged LOUDLY; silent CPU fallback
    '''     was observed in the field (2026-08-04) and must be visible (4017).
    ''' </summary>
    Public Class LlamaServerHost
        Implements IDisposable

        Public Property ExePath As String = ""
        Public Property ModelPath As String = ""
        Public Property Port As Integer = 5097
        Public Property GpuLayers As Integer = 99
        Public Property ContextTokens As Integer = 4096

        ''' <summary>Random per-launch API key passed to llama-server (--api-key) and
        ''' required on every request — closes the CORS-any-origin/no-key warning at
        ''' its root: a malicious page in a local browser can no longer script the
        ''' endpoint. Command-line visibility is same-user-only, which the browser
        ''' threat model cannot reach. Regenerated on every (re)start.</summary>
        Public ReadOnly Property ApiKey As String
            Get
                Return _apiKey
            End Get
        End Property
        Private _apiKey As String = ""

        Private ReadOnly _lock As New Object()
        Private _process As Process
        Private _startTask As Task(Of Boolean)
        Private _deliberateStop As Boolean
        Private _restartCount As Integer
        Private _modelReady As Boolean
        Private _vulkanDeviceSeen As Boolean
        Private _gpuLayersSeen As Boolean

        Private Shared ReadOnly _httpClient As New HttpClient() With {.Timeout = TimeSpan.FromSeconds(30)}

        ''' <summary>Process alive (a restart in progress also counts as running).</summary>
        Public ReadOnly Property IsRunning As Boolean
            Get
                SyncLock _lock
                    If _process IsNot Nothing AndAlso Not _process.HasExited Then Return True
                    Return _startTask IsNot Nothing AndAlso Not _startTask.IsCompleted
                End SyncLock
            End Get
        End Property

        ''' <summary>True only after health OK AND warm-up completed — gates
        ''' SalamandraTranslationBackend.IsAvailable, so the room readiness probe
        ''' holds "preparing" until the first real commit will actually be fast.</summary>
        Public ReadOnly Property IsModelLoaded As Boolean
            Get
                Return _modelReady
            End Get
        End Property

        ''' <summary>
        ''' Idempotent start: concurrent callers (several rooms starting at once, the
        ''' benchmark, an Options save) all share ONE launch task. Callers may
        ''' fire-and-forget or await. Never blocks the calling thread.
        ''' </summary>
        Public Function EnsureStartedAsync() As Task(Of Boolean)
            SyncLock _lock
                If _modelReady Then Return Task.FromResult(True)
                If _startTask IsNot Nothing AndAlso Not _startTask.IsCompleted Then Return _startTask
                If PythonSidecarHost.GlobalShutdown Then Return Task.FromResult(False)
                _deliberateStop = False
                _startTask = Task.Run(Function() StartAndWarmAsync())
                Return _startTask
            End SyncLock
        End Function

        Private Async Function StartAndWarmAsync() As Task(Of Boolean)
            Try
                If Not File.Exists(ExePath) Then
                    AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"llama-server.exe not found at {ExePath} — install 'llama.cpp Server (Vulkan)' via the Download Manager")
                    Return False
                End If
                If Not File.Exists(ModelPath) Then
                    AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"Salamandra model not found at {ModelPath} — install 'Salamandra Translation Model' via the Download Manager")
                    Return False
                End If

                ProcessHelper.KillProcessOnPort(Port)
                Await Task.Delay(500)

                ' FACTS ONLY about the device (owner's rule 2026-08-04: no guessing in
                ' logs — say what the system reported, or say nothing): ask llama-server
                ' itself to enumerate devices and log its answer verbatim. Only a
                ' positive "no Vulkan device" answer earns a warning.
                Await LogReportedDevicesAsync()

                ' -lv 4: at the default verbosity llama-server prints neither the
                ' device nor the layer-offload lines (field 2026-08-04) — raise it
                ' so the offload FACT is emitted and can be logged verbatim.
                _apiKey = Convert.ToHexString(Security.Cryptography.RandomNumberGenerator.GetBytes(16))

                Dim psi As New ProcessStartInfo() With {
                    .FileName = ExePath,
                    .Arguments = $"-m ""{ModelPath}"" --port {Port} --host 127.0.0.1 -ngl {GpuLayers} -c {ContextTokens} --parallel 1 -lv 4 --api-key {_apiKey}",
                    .WorkingDirectory = Path.GetDirectoryName(ExePath),
                    .UseShellExecute = False,
                    .CreateNoWindow = True,
                    .RedirectStandardOutput = True,
                    .RedirectStandardError = True,
                    .StandardOutputEncoding = Text.Encoding.UTF8,
                    .StandardErrorEncoding = Text.Encoding.UTF8
                }

                AppLogger.Log(LogEvents.TRANS_LLAMA, $"starting llama-server: port={Port} ngl={GpuLayers} ctx={ContextTokens} model={Path.GetFileName(ModelPath)}")
                _vulkanDeviceSeen = False
                _gpuLayersSeen = False

                Dim proc As New Process() With {.StartInfo = psi, .EnableRaisingEvents = True}
                AddHandler proc.Exited, AddressOf OnProcessExited
                SyncLock _lock
                    _process = proc
                End SyncLock

                proc.Start()

                ' Drain BOTH pipes line-by-line (4KB pipe rule) and parse as we go —
                ' the Vulkan device / offload lines arrive on stderr during load.
                Dim drainOut = Task.Run(Sub() DrainPipe(Function() proc.StandardOutput.ReadLine()))
                Dim drainErr = Task.Run(Sub() DrainPipe(Function() proc.StandardError.ReadLine()))

                ' Readiness from llama-server's OWN state (WaitForStateAsync, no idle
                ' timer): /health answers 503 "Loading model" from ~0.1s after launch
                ' until the model is in, then 200 (measured 2026-12-25, b10242). The old
                ' idle window counted only printed lines as progress, but a cold first
                ' load after boot reads the 4 GB GGUF silently - field 2026-12-25 12:55:
                ' 15.5s without a line -> "NO PROGRESS for 15s" -> the loading server was
                ' killed; the room's restart a minute later (file now cached) was ready
                ' in 3s. A dead process still fails immediately.
                Dim readiness = Await SidecarReadiness.WaitForStateAsync(
                    $"llama-server (port {Port})",
                    Async Function(probeCt)
                        ' Send the key here too — some builds exempt /health from
                        ' --api-key auth, some don't; the header is correct either way.
                        Dim hreq As New HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{Port}/health")
                        hreq.Headers.Authorization = New Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey)
                        Using resp = Await _httpClient.SendAsync(hreq, probeCt).ConfigureAwait(False)
                            Dim body = Await resp.Content.ReadAsStringAsync(probeCt).ConfigureAwait(False)
                            Return HealthState(CInt(resp.StatusCode), body)
                        End Using
                    End Function,
                    Function() Not proc.HasExited,
                    Threading.CancellationToken.None).ConfigureAwait(False)
                If readiness.Outcome = ReadinessOutcome.ProcessExited Then
                    Dim exitCode = -1
                    Try : exitCode = proc.ExitCode : Catch : End Try
                    AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"llama-server exited during startup (code {exitCode}) — see 94xx log lines")
                    Return False
                End If
                If readiness.Outcome <> ReadinessOutcome.Ready Then
                    AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"llama-server did not become healthy ({readiness.Outcome}{If(String.IsNullOrEmpty(readiness.LastProbeError), "", ": " & readiness.LastProbeError)}) — stopping it")
                    [Stop]()
                    Return False
                End If

                ' Warm-up, BOTH pipeline shapes: a short generation compiles the
                ' small-batch path; a context-length one compiles the large-batch
                ' path (the ~5s one-time shader compile observed on PARA-en).
                Dim swShort = Diagnostics.Stopwatch.StartNew()
                Dim okShort = Await WarmupCompletionAsync(
                    "<|im_start|>user" & vbLf & "Translate the following text from English into Spanish." & vbLf &
                    "English: Hello." & vbLf & "Spanish:<|im_end|>" & vbLf & "<|im_start|>assistant" & vbLf, 16)
                swShort.Stop()

                Dim longSrc = String.Join(" ", Enumerable.Repeat("The quick brown fox jumps over the lazy dog near the riverbank while the bells ring.", 12))
                Dim swLong = Diagnostics.Stopwatch.StartNew()
                Dim okLong = Await WarmupCompletionAsync(
                    "<|im_start|>user" & vbLf & "Translate the following text from English into Spanish." & vbLf &
                    "English: " & longSrc & vbLf & "Spanish:<|im_end|>" & vbLf & "<|im_start|>assistant" & vbLf, 24)
                swLong.Stop()

                If Not (okShort AndAlso okLong) Then
                    AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, "llama-server warm-up failed — backend stays unavailable")
                    [Stop]()
                    Return False
                End If

                SyncLock _lock
                    _modelReady = True
                    _restartCount = 0
                End SyncLock
                AppLogger.Log(LogEvents.TRANS_LLAMA, $"Salamandra ready — warm-up short={swShort.ElapsedMilliseconds}ms, context-length={swLong.ElapsedMilliseconds}ms")
                Return True
            Catch ex As Exception
                AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"llama-server start failed: {ex.Message}")
                Return False
            End Try
        End Function

        ''' <summary>llama-server's /health answer as an engine state: 2xx = ready,
        ''' 503 = still loading the model (its documented "Loading model" answer),
        ''' anything else = failed, with the code and body as the reason.</summary>
        Public Shared Function HealthState(statusCode As Integer, body As String) As EngineStateResult
            If statusCode >= 200 AndAlso statusCode < 300 Then Return EngineStateResult.Ready()
            If statusCode = 503 Then Return EngineStateResult.Starting()
            Dim detail = If(body, "").Trim()
            If detail.Length > 200 Then detail = detail.Substring(0, 200)
            Return EngineStateResult.Failed($"/health answered HTTP {statusCode}: {detail}")
        End Function

        ''' <summary>Ask llama-server itself what devices it sees (--list-devices, the
        ''' authoritative answer) and log the output VERBATIM. Warns only on the
        ''' positive fact "no Vulkan device listed"; reports nothing otherwise.</summary>
        Private Async Function LogReportedDevicesAsync() As Task
            Try
                Dim psi As New ProcessStartInfo() With {
                    .FileName = ExePath,
                    .Arguments = "--list-devices",
                    .WorkingDirectory = Path.GetDirectoryName(ExePath),
                    .UseShellExecute = False,
                    .CreateNoWindow = True,
                    .RedirectStandardOutput = True,
                    .RedirectStandardError = True
                }
                Using proc = Process.Start(psi)
                    Dim stderrTask = proc.StandardError.ReadToEndAsync()
                    Dim stdout = Await proc.StandardOutput.ReadToEndAsync()
                    Dim stderr = Await stderrTask
                    proc.WaitForExit(10000)
                    Dim combined = (stdout & vbLf & stderr)
                    Dim sawAny = False
                    For Each line In combined.Split(ControlChars.Lf)
                        Dim t = line.Trim()
                        If t.Length = 0 OrElse t.StartsWith("Available devices", StringComparison.OrdinalIgnoreCase) Then Continue For
                        If t.IndexOf("Vulkan", StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                           t.IndexOf("device", StringComparison.OrdinalIgnoreCase) >= 0 Then
                            AppLogger.Log(LogEvents.TRANS_LLAMA, $"llama-server --list-devices: {t}")
                            If t.IndexOf("Vulkan", StringComparison.OrdinalIgnoreCase) >= 0 Then sawAny = True
                        End If
                    Next
                    If Not sawAny AndAlso combined.IndexOf("Available devices", StringComparison.OrdinalIgnoreCase) >= 0 Then
                        ' Positive answer, zero Vulkan devices — that IS the fact.
                        AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM,
                            "llama-server --list-devices reported no Vulkan device — this run will use the CPU (~10x slower translations)")
                    End If
                End Using
            Catch ex As Exception
                ' Enumeration probe failed — we have no device information; per the
                ' facts-only rule, log the probe failure and claim nothing.
                AppLogger.Log(LogEvents.TRANS_LLAMA, $"--list-devices probe failed ({ex.Message}) — no device information available")
            End Try
        End Function

        Private Async Function WarmupCompletionAsync(prompt As String, nPredict As Integer) As Task(Of Boolean)
            Try
                Dim payload = JsonSerializer.Serialize(New With {
                    Key .prompt = prompt, Key .n_predict = nPredict, Key .temperature = 0,
                    Key .stop = New String() {"<|im_end|>"}, Key .cache_prompt = False})
                Using cts As New CancellationTokenSource(TimeSpan.FromSeconds(60))
                    Dim req As New HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{Port}/completion")
                    req.Headers.Authorization = New Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey)
                    req.Content = New StringContent(payload, Text.Encoding.UTF8, "application/json")
                    Dim resp = Await _httpClient.SendAsync(req, cts.Token)
                    Return resp.IsSuccessStatusCode
                End Using
            Catch ex As Exception
                AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"warm-up request failed: {ex.Message}")
                Return False
            End Try
        End Function

        Private Sub DrainPipe(readLine As Func(Of String))
            Try
                Do
                    Dim line = readLine()
                    If line Is Nothing Then Exit Do
                    RouteServerLine(line)
                Loop
            Catch
                ' Pipe closes on process exit — normal, nothing to log.
            End Try
        End Sub

        ' b10242 llama-SERVER prefixes every line "0.04.632.054 I content" (elapsed +
        ' level letter) — unlike llama-completion. Field lesson 2026-08-04: this
        ' prefix broke the original StartsWith-based routing AND hid the device line.
        Private Shared ReadOnly _serverLinePrefix As New Text.RegularExpressions.Regex(
            "^\d+[\.\d]*\s+([IWED])\s+", Text.RegularExpressions.RegexOptions.Compiled)

        ''' <summary>Severity-route a llama-server output line, and watch for the
        ''' Vulkan device + layer-offload lines (never silent about the device).</summary>
        Private Sub RouteServerLine(line As String)
            If String.IsNullOrWhiteSpace(line) Then Return
            Dim trimmed = line.Trim()
            Dim level As Char = " "c
            Dim m = _serverLinePrefix.Match(trimmed)
            If m.Success Then
                level = m.Groups(1).Value(0)
                trimmed = trimmed.Substring(m.Length).Trim()
            End If

            ' Device detection: "ggml_vulkan: Found N Vulkan devices" /
            ' "ggml_vulkan: 0 = NVIDIA GeForce ..." — accept any credible shape.
            If trimmed.IndexOf("vulkan", StringComparison.OrdinalIgnoreCase) >= 0 AndAlso
               (trimmed.IndexOf("device", StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                Text.RegularExpressions.Regex.IsMatch(trimmed, "(NVIDIA|GeForce|Radeon|AMD|Intel|Arc)", Text.RegularExpressions.RegexOptions.IgnoreCase)) Then
                _vulkanDeviceSeen = True
                AppLogger.Log(LogEvents.TRANS_LLAMA, $"device: {trimmed}")
                Return
            End If
            Dim offloadIdx = trimmed.IndexOf("offloaded", StringComparison.OrdinalIgnoreCase)
            If Not _gpuLayersSeen AndAlso offloadIdx >= 0 AndAlso trimmed.IndexOf("layers", StringComparison.OrdinalIgnoreCase) > offloadIdx Then
                _gpuLayersSeen = True
                If Text.RegularExpressions.Regex.IsMatch(trimmed, "offloaded\s+0\s*/") Then
                    AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"0 layers offloaded to GPU — running on CPU: {trimmed}")
                Else
                    ' A successful offload proves the GPU even if the enumeration
                    ' line slipped past — never warn falsely.
                    _vulkanDeviceSeen = True
                    AppLogger.Log(LogEvents.TRANS_LLAMA, $"{trimmed}")
                End If
                Return
            End If

            Select Case level
                Case "E"c
                    AppLogger.Log(LogEvents.LLAMA_SERVER_LOG_ERROR, trimmed)
                Case "W"c
                    ' The RAM prompt cache evicting its oldest entry when full is normal
                    ' operation, not a fault, but the server tags it W: hundreds per
                    ' session once the cache fills (field 2026-10-05: 413 lines).
                    If trimmed.IndexOf("making room for prompt cache entry", StringComparison.Ordinal) >= 0 Then
                        AppLogger.Log(LogEvents.LLAMA_SERVER_LOG_DEBUG, trimmed)
                    Else
                        AppLogger.Log(LogEvents.LLAMA_SERVER_LOG_WARN, trimmed)
                    End If
                Case "D"c
                    AppLogger.Log(LogEvents.LLAMA_SERVER_LOG_DEBUG, trimmed)
                Case Else
                    ' No level letter (early ggml/loader banner) or "I": load-time
                    ' lines are Info; per-request slot chatter goes to Debug.
                    ' At -lv 4 the server also dumps its sampler settings per request
                    ' ("repeat_last_n = …", "top_k = …") — chatter, Debug bucket.
                    If trimmed.StartsWith("slot ") OrElse trimmed.StartsWith("srv ") OrElse
                       trimmed.StartsWith("repeat_last_n") OrElse trimmed.StartsWith("top_k") OrElse
                       trimmed.StartsWith("dry_multiplier") OrElse trimmed.StartsWith("mirostat") OrElse
                       trimmed.StartsWith("sampler") OrElse
                       trimmed.IndexOf("processing task", StringComparison.OrdinalIgnoreCase) >= 0 Then
                        AppLogger.Log(LogEvents.LLAMA_SERVER_LOG_DEBUG, trimmed)
                    ElseIf trimmed.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 Then
                        AppLogger.Log(LogEvents.LLAMA_SERVER_LOG_ERROR, trimmed)
                    Else
                        AppLogger.Log(LogEvents.LLAMA_SERVER_LOG, trimmed)
                    End If
            End Select
        End Sub

        Private Sub OnProcessExited(sender As Object, e As EventArgs)
            Dim code = -1
            Try : code = _process.ExitCode : Catch : End Try
            SyncLock _lock
                _modelReady = False
            End SyncLock

            If _deliberateStop OrElse PythonSidecarHost.GlobalShutdown Then
                AppLogger.Log(LogEvents.TRANS_LLAMA, $"llama-server stopped (code {code})")
                Return
            End If

            SyncLock _lock
                _restartCount += 1
                If _restartCount > 1 Then
                    AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM,
                        $"llama-server exited unexpectedly again (code {code}) — giving up. Salamandra is unavailable; the orchestrator falls back to the local NLLB engine when it is running.")
                    Return
                End If
                AppLogger.Log(LogEvents.TRANS_LLAMA_PROBLEM, $"llama-server exited unexpectedly (code {code}) — restarting once in 5s")
                _startTask = Task.Run(Async Function()
                                          Await Task.Delay(5000)
                                          If PythonSidecarHost.GlobalShutdown OrElse _deliberateStop Then Return False
                                          Return Await StartAndWarmAsync()
                                      End Function)
            End SyncLock
        End Sub

        Public Sub [Stop]()
            SyncLock _lock
                _deliberateStop = True
                _modelReady = False
            End SyncLock
            Try
                Dim proc = _process
                If proc IsNot Nothing AndAlso Not proc.HasExited Then
                    ' llama-server has no graceful-shutdown endpoint worth waiting on.
                    proc.Kill(True)
                    proc.WaitForExit(4000)
                End If
            Catch
                ' Already gone.
            End Try
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            [Stop]()
        End Sub
    End Class
End Namespace
