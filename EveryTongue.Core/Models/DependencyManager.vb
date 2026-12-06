Imports System.Diagnostics
Imports System.IO
Imports System.IO.Compression
Imports System.Net.Http
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports EveryTongue.Services.Infrastructure
Imports EveryTongue.Services.Tts

Namespace Models

    Public Enum ToolStatus
        Missing
        Installed
        UpdateAvailable
        UpToDate
        CheckFailed
    End Enum

    Public Class ToolState
        Public Property Name As String = ""
        Public Property Status As ToolStatus = ToolStatus.Missing
        Public Property InstalledVersion As String = ""
        Public Property LatestVersion As String = ""
        Public Property DownloadUrl As String = ""
    End Class

    Public Class DependencyManager

        Private Shared ReadOnly _client As New HttpClient()
        Private ReadOnly _toolsDir As String
        Private ReadOnly _config As AppConfig
        Private _versions As Dictionary(Of String, String)

        Private Shared ReadOnly _downloadClient As New HttpClient()

        ' Cache of GitHub "releases" responses, keyed by URL. Several tool checks hit
        ' the same endpoint in one refresh — caching dedups them, and a stale entry is
        ' reused if the API rate-limits (HTTP 403). PERSISTED to disk so app RESTARTS
        ' within the TTL make ZERO GitHub calls — a dev session of many restarts was
        ' burning the anonymous 60/hour budget (UPDATE_ERROR 6402) because the old
        ' in-memory cache died with each process.
        Private Shared ReadOnly _releaseListCacheLock As New Object()
        Private Shared ReadOnly _releaseListCache As New Dictionary(Of String, (FetchedUtc As DateTime, Json As String))()
        Private Shared ReadOnly _releaseListTtl As TimeSpan = TimeSpan.FromMinutes(30)
        Private Shared ReadOnly _releaseRefreshMinAge As TimeSpan = TimeSpan.FromMinutes(2)
        Private Shared _releaseCacheLoaded As Boolean

        Private Shared ReadOnly Property ReleaseCachePath As String
            Get
                ' ConfigManager.ConfigDirectory honours EVERYTONGUE_CONFIG_DIR — this
                ' cache exists to survive restarts (GitHub 60/hour anonymous budget),
                ' so in a container it must live on the volume, not the image layer.
                Return Path.Combine(ConfigManager.ConfigDirectory, "github-cache.json")
            End Get
        End Property

        ''' <summary>Load the persisted release cache once per process (best-effort). Callers hold the lock.</summary>
        Private Shared Sub EnsureReleaseCacheLoaded()
            If _releaseCacheLoaded Then Return
            _releaseCacheLoaded = True
            Try
                If Not File.Exists(ReleaseCachePath) Then Return
                Using doc = JsonDocument.Parse(File.ReadAllText(ReleaseCachePath))
                    For Each prop In doc.RootElement.EnumerateObject()
                        Dim fetched = prop.Value.GetProperty("fetchedUtc").GetDateTime()
                        Dim body = prop.Value.GetProperty("json").GetString()
                        If Not String.IsNullOrEmpty(body) Then _releaseListCache(prop.Name) = (fetched, body)
                    Next
                End Using
            Catch
                ' Corrupt/unreadable cache is not an error — it just means fresh fetches.
            End Try
        End Sub

        ''' <summary>Persist the release cache (best-effort). Callers hold the lock.</summary>
        Private Shared Sub SaveReleaseCache()
            Try
                Directory.CreateDirectory(Path.GetDirectoryName(ReleaseCachePath))
                Using ms As New MemoryStream()
                    Using w As New Utf8JsonWriter(ms)
                        w.WriteStartObject()
                        For Each kvp In _releaseListCache
                            w.WriteStartObject(kvp.Key)
                            w.WriteString("fetchedUtc", kvp.Value.FetchedUtc)
                            w.WriteString("json", kvp.Value.Json)
                            w.WriteEndObject()
                        Next
                        w.WriteEndObject()
                    End Using
                    File.WriteAllBytes(ReleaseCachePath, ms.ToArray())
                End Using
            Catch
                ' Best-effort — a failed save just means a fetch after the next restart.
            End Try
        End Sub

        Shared Sub New()
            _client.DefaultRequestHeaders.UserAgent.ParseAdd("EveryTongue-DependencyManager")
            _client.Timeout = TimeSpan.FromSeconds(30)

            _downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("EveryTongue-DependencyManager")
            _downloadClient.Timeout = TimeSpan.FromMinutes(30)
        End Sub

        Public Sub New(config As AppConfig, toolsDir As String)
            _config = config
            _toolsDir = toolsDir
            If Not Directory.Exists(_toolsDir) Then
                Directory.CreateDirectory(_toolsDir)
            End If
            _versions = LoadVersions()
        End Sub

        ' ──────────────────────────────────────────
        '  Version tracking (tool-versions.json)
        ' ──────────────────────────────────────────

        Private Function VersionsFilePath() As String
            Return Path.Combine(_toolsDir, "tool-versions.json")
        End Function

        Private Function LoadVersions() As Dictionary(Of String, String)
            Try
                Dim path = VersionsFilePath()
                If File.Exists(path) Then
                    Dim json = File.ReadAllText(path)
                    Return JsonSerializer.Deserialize(Of Dictionary(Of String, String))(json)
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"Failed to load tool versions: {ex.Message}")
            End Try
            Return New Dictionary(Of String, String)()
        End Function

        Private Sub SaveVersion(toolName As String, version As String)
            _versions(toolName) = version
            Try
                Dim json = JsonSerializer.Serialize(_versions, New JsonSerializerOptions With {.WriteIndented = True})
                File.WriteAllText(VersionsFilePath(), json)
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"Failed to save tool versions: {ex.Message}")
            End Try
        End Sub

        Private Function GetSavedVersion(toolName As String) As String
            Dim ver As String = Nothing
            If _versions.TryGetValue(toolName, ver) Then Return ver
            Return ""
        End Function

        Public ReadOnly Property ToolsDirectory As String
            Get
                Return _toolsDir
            End Get
        End Property

        ' ──────────────────────────────────────────
        '  Check all tools
        ' ──────────────────────────────────────────

        Public Async Function CheckAllToolsAsync() As Task(Of List(Of ToolState))
            Dim tasks As New List(Of Task(Of ToolState)) From {
                CheckYtDlpAsync(),
                CheckFfmpegAsync(),
                CheckModelAsync(),
                CheckSubtitleEditAsync(),
                CheckWhisperServerAsync(),
                CheckWhisperServerCudaAsync(),
                CheckGgmlModelAsync(),
                CheckFasterWhisperModelAsync(),
                CheckSileroVadModelAsync(),
                CheckNllbModelAsync(),
                CheckNllb33bModelAsync(),
                CheckSalamandraModelAsync(),
                CheckLlamaServerAsync(),
                CheckPiperAsync(),
                CheckAwsSdkAsync(),
                CheckWhisperCliAsync(),
                CheckSatModelAsync()
            }
            Await Task.WhenAll(tasks)
            Return tasks.Select(Function(t) t.Result).ToList()
        End Function

        Public Function GetMissingTools(states As List(Of ToolState)) As List(Of ToolState)
            Return states.Where(Function(s) s.Status = ToolStatus.Missing).ToList()
        End Function

        Public Function GetUpdatableTools(states As List(Of ToolState)) As List(Of ToolState)
            Return states.Where(Function(s) s.Status = ToolStatus.UpdateAvailable).ToList()
        End Function

        ' ──────────────────────────────────────────
        '  yt-dlp
        ' ──────────────────────────────────────────

        Private Function YtDlpInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathYtdlp)
        End Function

        Private Function YtDlpDownloadPath() As String
            Return Path.Combine(_toolsDir, "yt-dlp.exe")
        End Function

        Public Async Function CheckYtDlpAsync() As Task(Of ToolState)
            Dim state As New ToolState With {.Name = "yt-dlp"}
            Try
                Dim installedPath = YtDlpInstalledPath()
                If File.Exists(installedPath) Then
                    state.InstalledVersion = GetSavedVersion("yt-dlp")
                    ' Fall back to running --version if no saved version
                    If String.IsNullOrEmpty(state.InstalledVersion) Then
                        state.InstalledVersion = Await GetProcessOutputAsync(installedPath, "--version")
                        ' Persist the detected version for future checks
                        If Not String.IsNullOrEmpty(state.InstalledVersion) Then
                            SaveVersion("yt-dlp", state.InstalledVersion)
                        End If
                    End If
                    If String.IsNullOrEmpty(state.InstalledVersion) Then state.InstalledVersion = "unknown"
                    state.Status = ToolStatus.Installed
                End If

                Dim release = Await FindLatestAssetAsync("yt-dlp/yt-dlp", "^yt-dlp\.exe$")
                If release IsNot Nothing Then
                    state.LatestVersion = release.Value.TagName
                    state.DownloadUrl = release.Value.Url

                    If state.Status = ToolStatus.Installed Then
                        state.Status = CompareVersionTags(state.InstalledVersion, state.LatestVersion)
                    End If
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"yt-dlp check failed: {ex.Message}")
                If state.Status = ToolStatus.Missing Then state.Status = ToolStatus.CheckFailed
            End Try
            Return state
        End Function

        Public Async Function DownloadYtDlpAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Await DownloadFileAsync(url, YtDlpDownloadPath(), progress)
        End Function

        ' ──────────────────────────────────────────
        '  FFmpeg + FFprobe
        ' ──────────────────────────────────────────

        Private Function FfmpegInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathFfmpeg)
        End Function

        Private Function FfprobeInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathFfprobe)
        End Function

        Public Async Function CheckFfmpegAsync() As Task(Of ToolState)
            Dim state As New ToolState With {.Name = "FFmpeg"}
            Try
                Dim ffmpegPath = FfmpegInstalledPath()
                Dim ffprobePath = FfprobeInstalledPath()
                If File.Exists(ffmpegPath) AndAlso File.Exists(ffprobePath) Then
                    state.InstalledVersion = GetSavedVersion("FFmpeg")
                    If String.IsNullOrEmpty(state.InstalledVersion) Then
                        Dim output = Await GetProcessOutputAsync(ffmpegPath, "-version")
                        Dim m = Regex.Match(output, "ffmpeg version (\S+)")
                        state.InstalledVersion = If(m.Success, m.Groups(1).Value, "unknown")
                    End If
                    state.Status = ToolStatus.Installed
                End If

                ' The repo moved from BtbN/FFmpeg-Builds to FFmpeg-Builds/FFmpeg-Builds
                ' (GitHub redirects the old name; use the current one).
                Dim release = Await FindLatestAssetAsync("FFmpeg-Builds/FFmpeg-Builds", "ffmpeg-master-latest-win64-gpl\.zip$")
                If release IsNot Nothing Then
                    state.LatestVersion = release.Value.TagName
                    state.DownloadUrl = release.Value.Url

                    ' FFmpeg uses rolling "autobuild-*" tags with no meaningful semver —
                    ' if the exe exists, treat as up to date and save the tag
                    If state.Status = ToolStatus.Installed Then
                        If String.IsNullOrEmpty(GetSavedVersion("FFmpeg")) Then
                            SaveVersion("FFmpeg", state.LatestVersion)
                            state.InstalledVersion = state.LatestVersion
                        End If
                        state.Status = ToolStatus.UpToDate
                    End If
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"FFmpeg check failed: {ex.Message}")
                If state.Status = ToolStatus.Missing Then state.Status = ToolStatus.CheckFailed
            End Try
            Return state
        End Function

        Public Async Function DownloadFfmpegAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim zipPath = Path.Combine(_toolsDir, "ffmpeg-temp.zip")
            Try
                Await DownloadFileAsync(url, zipPath, progress)
                ExtractFilesFromZip(zipPath, {"ffmpeg.exe", "ffprobe.exe"}, _toolsDir)
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  GGML Model
        ' ──────────────────────────────────────────

        Private Function ModelInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathModel)
        End Function

        Private Function ModelDownloadPath() As String
            Return Path.Combine(_toolsDir, "ggml-large-v3.bin")
        End Function

        Public Function CheckModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "Whisper Model (ggml-large-v3)",
                .DownloadUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3.bin"
            }
            If File.Exists(ModelInstalledPath()) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadModelAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Await DownloadFileAsync(url, ModelDownloadPath(), progress)
        End Function

        ' ──────────────────────────────────────────
        '  SubtitleEdit
        ' ──────────────────────────────────────────

        Private Function SubtitleEditInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathSubtitleEdit)
        End Function

        Private Function SubtitleEditDownloadDir() As String
            Return Path.Combine(_toolsDir, "SubtitleEdit")
        End Function

        Public Async Function CheckSubtitleEditAsync() As Task(Of ToolState)
            Dim state As New ToolState With {.Name = "Subtitle Edit"}
            Try
                Dim sePath = SubtitleEditInstalledPath()
                If File.Exists(sePath) Then
                    state.InstalledVersion = GetSavedVersion("Subtitle Edit")
                    state.Status = ToolStatus.Installed
                End If

                ' v5.0.0 renamed the portable zip SE<nn>.zip → SubtitleEdit-Windows-x64.zip
                ' (must not match -ARM64 or -Setup.exe). Keep the old name as a fallback.
                Dim release = Await FindLatestAssetAsync("SubtitleEdit/subtitleedit", "^(SubtitleEdit-Windows-x64\.zip|SE\d+\.zip)$")
                If release IsNot Nothing Then
                    state.LatestVersion = release.Value.TagName
                    state.DownloadUrl = release.Value.Url

                    If state.Status = ToolStatus.Installed Then
                        If String.IsNullOrEmpty(state.InstalledVersion) Then
                            ' No saved version but exe exists — assume current, save latest
                            SaveVersion("Subtitle Edit", state.LatestVersion)
                            state.InstalledVersion = state.LatestVersion
                            state.Status = ToolStatus.UpToDate
                        Else
                            state.Status = CompareVersionTags(state.InstalledVersion, state.LatestVersion)
                        End If
                    End If
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"Subtitle Edit check failed: {ex.Message}")
                If state.Status = ToolStatus.Missing Then state.Status = ToolStatus.CheckFailed
            End Try
            Return state
        End Function

        Public Async Function DownloadSubtitleEditAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim zipPath = Path.Combine(_toolsDir, "subtitleedit-temp.zip")
            Try
                Await DownloadFileAsync(url, zipPath, progress)
                Dim seDir = SubtitleEditDownloadDir()
                If Not Directory.Exists(seDir) Then Directory.CreateDirectory(seDir)
                ExtractAllFromZip(zipPath, seDir)
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  Python Embedded + Translation pip deps
        ' ──────────────────────────────────────────

        Private Function PythonEmbedDir() As String
            Return Path.Combine(_toolsDir, "python-embed")
        End Function

        Private Function PythonExePath() As String
            Return Path.Combine(PythonEmbedDir(), "python.exe")
        End Function

        Public Function CheckPythonEmbedAsync() As Task(Of ToolState)
            Dim state As New ToolState With {.Name = "Python Embedded"}
            If File.Exists(PythonExePath()) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadPythonEmbedAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim embedDir = PythonEmbedDir()
            Dim zipPath = Path.Combine(_toolsDir, "python-embed-temp.zip")
            Try
                Dim url = "https://www.python.org/ftp/python/3.12.9/python-3.12.9-embed-amd64.zip"
                Await DownloadFileAsync(url, zipPath, progress)

                ' Extract to python-embed/
                If Directory.Exists(embedDir) Then Directory.Delete(embedDir, True)
                ZipFile.ExtractToDirectory(zipPath, embedDir)

                ' Enable import site in python312._pth so pip works
                Dim pthFile = Path.Combine(embedDir, "python312._pth")
                If File.Exists(pthFile) Then
                    Dim lines = File.ReadAllLines(pthFile).ToList()
                    Dim found = False
                    For i = 0 To lines.Count - 1
                        If lines(i).TrimStart().StartsWith("#") AndAlso lines(i).Contains("import site") Then
                            lines(i) = "import site"
                            found = True
                            Exit For
                        End If
                    Next
                    If Not found Then lines.Add("import site")
                    File.WriteAllLines(pthFile, lines)
                End If

                ' Download and run get-pip.py
                Dim getPipPath = Path.Combine(embedDir, "get-pip.py")
                Await DownloadFileAsync("https://bootstrap.pypa.io/get-pip.py", getPipPath, Nothing)
                Await RunProcessAsync(PythonExePath(), $"""{getPipPath}""", embedDir)
                If File.Exists(getPipPath) Then File.Delete(getPipPath)
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        Public Async Function InstallPythonDepsAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim translateReq = Path.Combine(_toolsDir, "translate-server", "requirements.txt")
            Dim liveReq = Path.Combine(_toolsDir, "live-server", "requirements.txt")

            If Not File.Exists(translateReq) AndAlso Not File.Exists(liveReq) Then
                Throw New FileNotFoundException("No requirements.txt files found")
            End If

            ' Install each requirements file separately, falling back to individual packages
            Dim translateFailed = False
            If File.Exists(translateReq) Then
                Try
                    Await RunProcessAsync(PythonExePath(),
                        $"-m pip install -r ""{translateReq}"" --no-warn-script-location", _toolsDir, 600000)
                Catch ex As Exception
                    AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"InstallPythonDepsAsync: Translation requirements install failed — {ex.Message}")
                    translateFailed = True
                End Try
            End If

            ' Fallback: install core translation packages individually (nvidia-cublas may fail on non-CUDA)
            If translateFailed Then
                For Each pkg In {"ctranslate2", "sentencepiece", "fastapi", "uvicorn"}
                    Try
                        Await RunProcessAsync(PythonExePath(),
                            $"-m pip install {pkg} --no-warn-script-location", _toolsDir, 300000)
                    Catch ex As Exception
                        AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"InstallPythonDepsAsync: Failed to install package '{pkg}' — {ex.Message}")
                    End Try
                Next
            End If

            If File.Exists(liveReq) Then
                Try
                    Await RunProcessAsync(PythonExePath(),
                        $"-m pip install -r ""{liveReq}"" --no-warn-script-location", _toolsDir, 600000)
                Catch ex As Exception
                    AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"InstallPythonDepsAsync: Live requirements install failed — {ex.Message}")
                End Try
            End If

            ' Standalone packages not covered by requirements files
            For Each pkg In {"edge-tts", "faster-whisper"}
                Try
                    Await RunProcessAsync(PythonExePath(),
                        $"-m pip install {pkg} --no-warn-script-location", _toolsDir, 300000)
                Catch ex As Exception
                    AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"InstallPythonDepsAsync: {pkg} install failed — {ex.Message}")
                End Try
            Next
        End Function

        Public Function CheckPythonDepsStateAsync() As Task(Of ToolState)
            Dim state As New ToolState With {.Name = "Python Packages"}
            If CheckPythonDepsInstalled() Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        Public Function CheckPythonDepsInstalled() As Boolean
            Return GetMissingPythonPackages().Count = 0
        End Function

        ''' <summary>
        ''' Returns a list of Python package names that failed to import.
        ''' Empty list means all required packages are installed.
        ''' </summary>
        Public Function GetMissingPythonPackages() As List(Of String)
            ' The required list is DERIVED from the shipped requirements files —
            ' the same source InstallPythonDepsAsync installs from. A hardcoded
            ' copy here is exactly how pypdf got stranded dev-only (2026-07-31):
            ' the installer would have delivered it, but this check never asked
            ' for it, so the Download Manager showed "Up to date" with nothing
            ' to click. One source of truth now.
            Dim packages As New List(Of String)
            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            ' Cloud STT SDKs are required only when that engine is selected —
            ' optional for the offline whisper engines.
            Dim optionalSdks As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
                {"speechmatics-rt", "speechmatics"},
                {"google-cloud-speech", "google-cloud-stt"},
                {"azure-cognitiveservices-speech", "azure-speech"}}
            Dim sttBackend = If(_config.SttBackend, "")
            For Each reqFile In {Path.Combine(_toolsDir, "translate-server", "requirements.txt"),
                                 Path.Combine(_toolsDir, "live-server", "requirements.txt")}
                If Not File.Exists(reqFile) Then Continue For
                For Each raw In File.ReadAllLines(reqFile)
                    Dim line = raw.Trim()
                    If line.Length = 0 OrElse line.StartsWith("#") Then Continue For
                    ' Package name = everything before any version/extras specifier.
                    Dim name = line.Split("="c, "<"c, ">"c, "~"c, "!"c, ";"c, "["c)(0).Trim()
                    If name.Length = 0 OrElse Not seen.Add(name) Then Continue For
                    Dim requiredBackend As String = Nothing
                    If optionalSdks.TryGetValue(name, requiredBackend) AndAlso
                       Not sttBackend.Equals(requiredBackend, StringComparison.OrdinalIgnoreCase) Then
                        Continue For
                    End If
                    packages.Add(name)
                Next
            Next
            ' Extras installed outside the requirements files (see InstallPythonDepsAsync).
            If seen.Add("edge-tts") Then packages.Add("edge-tts")

            If Not File.Exists(PythonExePath()) Then
                Return New List(Of String) From {"(Python not installed)"}
            End If
            If packages.Count = 0 Then
                ' Requirements files missing next to the app — the install can't
                ' run either; surface it instead of reporting "all good".
                Return New List(Of String) From {"(requirements files not found)"}
            End If

            ' Single pip call to check all packages at once
            Try
                Dim psi As New Diagnostics.ProcessStartInfo With {
                    .FileName = PythonExePath(),
                    .Arguments = "-m pip show " & String.Join(" ", packages),
                    .UseShellExecute = False,
                    .RedirectStandardOutput = True,
                    .RedirectStandardError = True,
                    .CreateNoWindow = True
                }
                Dim output As String
                Using proc = Diagnostics.Process.Start(psi)
                    ' Drain stderr async to prevent pipe buffer deadlock
                    Dim stderrTask = proc.StandardError.ReadToEndAsync()
                    output = proc.StandardOutput.ReadToEnd()
                    stderrTask.Wait()
                    proc.WaitForExit(15000)
                End Using

                ' pip show lists "Name: xxx" for each found package
                Dim found As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
                For Each line In output.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries)
                    If line.StartsWith("Name: ", StringComparison.OrdinalIgnoreCase) Then
                        found.Add(line.Substring(6).Trim())
                    End If
                Next

                Return packages.Where(Function(p) Not found.Contains(p)).ToList()
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"GetMissingPythonPackages: Failed to check packages — {ex.Message}")
                Return packages.ToList()
            End Try
        End Function

        Public Function CheckTranslationDepsAsync() As Task(Of (pythonOk As Boolean, depsOk As Boolean, modelOk As Boolean))
            Dim pythonOk = File.Exists(PythonExePath())
            Dim depsOk = If(pythonOk, CheckPythonDepsInstalled(), False)

            ' Check the model directory for the currently selected backend
            Dim modelDir = AppConfig.ResolvePath(If(_config.TranslationModelPath, ".\nllb-model"))
            Dim modelType = If(_config.TranslationModelType, "nllb")
            Dim hasModelBin = Directory.Exists(modelDir) AndAlso File.Exists(Path.Combine(modelDir, "model.bin"))
            Dim hasSp As Boolean
            hasSp = File.Exists(Path.Combine(modelDir, "sentencepiece.bpe.model"))
            Dim modelOk = hasModelBin AndAlso hasSp

            Return Task.FromResult((pythonOk, depsOk, modelOk))
        End Function

        Private Shared Async Function RunProcessAsync(exePath As String, args As String,
                                                       workDir As String,
                                                       Optional timeoutMs As Integer = 300000,
                                                       Optional extraEnv As Dictionary(Of String, String) = Nothing) As Task
            Dim psi As New Diagnostics.ProcessStartInfo With {
                .FileName = exePath,
                .Arguments = args,
                .WorkingDirectory = workDir,
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True
            }
            ' Secrets (e.g. the HF token) travel via the child environment, never
            ' the command line (visible in any process list).
            If extraEnv IsNot Nothing Then
                For Each kvp In extraEnv
                    psi.Environment(kvp.Key) = kvp.Value
                Next
            End If
            Using proc = Diagnostics.Process.Start(psi)
                Dim stdoutTask = proc.StandardOutput.ReadToEndAsync()
                Dim stderrTask = proc.StandardError.ReadToEndAsync()
                Using cts As New Threading.CancellationTokenSource(timeoutMs)
                    Try
                        Await proc.WaitForExitAsync(cts.Token)
                    Catch ex As OperationCanceledException
                        Try : proc.Kill(True) : Catch killEx As Exception : AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"Failed to kill timed-out process: {killEx.Message}") : End Try
                        Throw New TimeoutException($"Process timed out after {timeoutMs / 1000}s")
                    End Try
                End Using
                Dim stderr = Await stderrTask
                If proc.ExitCode <> 0 Then
                    Dim stdout = Await stdoutTask
                    Throw New Exception($"Process exited with code {proc.ExitCode}: {If(stderr, stdout)}")
                End If
            End Using
        End Function

        ''' <summary>Like <see cref="RunProcessAsync"/> but returns the process stdout (both pipes drained per the 4KB-buffer rule).</summary>
        Private Shared Async Function RunProcessCaptureAsync(exePath As String, args As String,
                                                             workDir As String,
                                                             Optional timeoutMs As Integer = 300000) As Task(Of String)
            Dim psi As New Diagnostics.ProcessStartInfo With {
                .FileName = exePath,
                .Arguments = args,
                .WorkingDirectory = workDir,
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True
            }
            Using proc = Diagnostics.Process.Start(psi)
                Dim stdoutTask = proc.StandardOutput.ReadToEndAsync()
                Dim stderrTask = proc.StandardError.ReadToEndAsync()
                Using cts As New Threading.CancellationTokenSource(timeoutMs)
                    Try
                        Await proc.WaitForExitAsync(cts.Token)
                    Catch ex As OperationCanceledException
                        Try : proc.Kill(True) : Catch killEx As Exception : End Try
                        Throw New TimeoutException($"Process timed out after {timeoutMs / 1000}s")
                    End Try
                End Using
                Dim stdout = Await stdoutTask
                Dim stderr = Await stderrTask
                If proc.ExitCode <> 0 Then
                    Throw New Exception($"Process exited with code {proc.ExitCode}: {If(String.IsNullOrWhiteSpace(stderr), stdout, stderr)}")
                End If
                Return stdout
            End Using
        End Function

        ' ──────────────────────────────────────────
        '  NLLB Translation Model
        ' ──────────────────────────────────────────

        Private Function NllbModelDir() As String
            Return Path.Combine(_toolsDir, "nllb-model")
        End Function

        Public Function CheckNllbModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "NLLB Translation Model",
                .DownloadUrl = "https://huggingface.co/JustFrederik/nllb-200-1.3B-ct2-float16/resolve/main"
            }
            Dim modelDir = NllbModelDir()
            If Directory.Exists(modelDir) AndAlso
               File.Exists(Path.Combine(modelDir, "model.bin")) AndAlso
               File.Exists(Path.Combine(modelDir, "sentencepiece.bpe.model")) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadNllbModelAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim modelDir = NllbModelDir()
            If Not Directory.Exists(modelDir) Then Directory.CreateDirectory(modelDir)

            Dim baseUrl = "https://huggingface.co/JustFrederik/nllb-200-1.3B-ct2-float16/resolve/main"
            Dim files = {"model.bin", "sentencepiece.bpe.model", "shared_vocabulary.txt", "config.json", "tokenizer_config.json"}

            For Each f In files
                Dim destPath = Path.Combine(modelDir, f)
                If Not File.Exists(destPath) Then
                    Dim url = $"{baseUrl}/{f}"
                    Await DownloadFileAsync(url, destPath, progress)
                End If
            Next
        End Function

        ' ──────────────────────────────────────────
        '  NLLB 3.3B Translation Model
        ' ──────────────────────────────────────────

        Private Function Nllb33bModelDir() As String
            Return Path.Combine(_toolsDir, "nllb-3.3b-model")
        End Function

        Public Function CheckNllb33bModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "NLLB 3.3B Translation Model",
                .DownloadUrl = "https://huggingface.co/entai2965/nllb-200-3.3B-ctranslate2-float16/resolve/main"
            }
            Dim modelDir = Nllb33bModelDir()
            If Directory.Exists(modelDir) AndAlso
               File.Exists(Path.Combine(modelDir, "model.bin")) AndAlso
               File.Exists(Path.Combine(modelDir, "sentencepiece.bpe.model")) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadNllb33bModelAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim modelDir = Nllb33bModelDir()
            If Not Directory.Exists(modelDir) Then Directory.CreateDirectory(modelDir)

            Dim baseUrl = "https://huggingface.co/entai2965/nllb-200-3.3B-ctranslate2-float16/resolve/main"
            Dim files = {"model.bin", "sentencepiece.bpe.model", "shared_vocabulary.json", "config.json", "tokenizer_config.json"}

            For Each f In files
                Dim destPath = Path.Combine(modelDir, f)
                If Not File.Exists(destPath) Then
                    Dim url = $"{baseUrl}/{f}"
                    Await DownloadFileAsync(url, destPath, progress)
                End If
            Next
        End Function

        ''' <summary>
        ''' A release zip may or may not wrap its payload in one top-level folder.
        ''' When <paramref name="sentinelFile"/> is not at <paramref name="destDir"/>'s
        ''' root, find the subfolder that holds it and move its contents up.
        ''' Shared by the Piper and llama.cpp installers (extract-shared rule).
        ''' </summary>
        Private Shared Sub HoistNestedDirectory(destDir As String, sentinelFile As String)
            If File.Exists(Path.Combine(destDir, sentinelFile)) Then Return
            For Each subDir As String In Directory.GetDirectories(destDir)
                If File.Exists(Path.Combine(subDir, sentinelFile)) Then
                    For Each f As String In Directory.GetFiles(subDir)
                        File.Move(f, Path.Combine(destDir, Path.GetFileName(f)), True)
                    Next
                    For Each d As String In Directory.GetDirectories(subDir)
                        Dim destSubDir = Path.Combine(destDir, Path.GetFileName(d))
                        If Directory.Exists(destSubDir) Then Directory.Delete(destSubDir, True)
                        Directory.Move(d, destSubDir)
                    Next
                    Directory.Delete(subDir, True)
                    Exit For
                End If
            Next
        End Sub

        ' ──────────────────────────────────────────
        '  SalamandraTA (offline LLM translation): GGUF model + llama.cpp server
        ' ──────────────────────────────────────────

        ' Pinned release (Piper precedent): the llama-server stderr parsing and the
        ' validated prompt format are pinned to this build — bump deliberately.
        Private Shared ReadOnly LlamaServerReleaseUrl As String =
            "https://github.com/ggml-org/llama.cpp/releases/download/b10242/llama-b10242-bin-win-vulkan-x64.zip"
        ' Pinned to the commit that the prompt format was validated against (the
        ' "v1" branch). On 18 Sep 2026 BSC-LT replaced main with the v3 model
        ' (salamandraTA_7B_v3_q4_k_m.gguf) and deleted this file from main, so the
        ' main URL returned 404. A commit SHA cannot move; moving to v3 is a
        ' deliberate change that needs its own prompt validation.
        Private Const SalamandraRepo As String = "BSC-LT/salamandraTA-7B-instruct-GGUF"
        Private Const SalamandraRevision As String = "bfd04b43ea798636e693dd82ab133d287736464d"
        Private Const SalamandraFileName As String = "salamandraTA_7B_inst_q4.gguf"
        Private Shared ReadOnly SalamandraModelUrl As String =
            $"https://huggingface.co/{SalamandraRepo}/resolve/{SalamandraRevision}/{SalamandraFileName}"

        Private Function SalamandraModelFile() As String
            Return AppConfig.ResolvePath(If(_config?.SalamandraModelPath, ".\salamandra-model\salamandraTA_7B_inst_q4.gguf"))
        End Function

        Public Function CheckSalamandraModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "Salamandra Translation Model",
                .DownloadUrl = SalamandraModelUrl
            }
            If File.Exists(SalamandraModelFile()) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        ''' <summary>
        ''' 5.07 GB single-file GGUF. Preferred path: the embedded python +
        ''' huggingface_hub (hf_hub_download resumes partial downloads with
        ''' integrity checks — DownloadFileAsync has no Range-resume and a 30-min
        ''' client timeout, which a 5 GB file on a slow link will blow through).
        ''' Falls back to the direct stream when python/huggingface_hub is missing.
        ''' The model is ungated — no HF token needed.
        ''' </summary>
        Public Async Function DownloadSalamandraModelAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim dest = SalamandraModelFile()
            Dim destDir = Path.GetDirectoryName(dest)
            If Not Directory.Exists(destDir) Then Directory.CreateDirectory(destDir)

            Dim python = PythonExePath()
            If File.Exists(python) Then
                Try
                    AppLogger.Log(LogEvents.DL_DOWNLOAD_START, "Salamandra model via huggingface_hub (resumable; ~5.1 GB, progress shown at completion)")
                    Await RunProcessAsync(python,
                        "-c ""from huggingface_hub import hf_hub_download; hf_hub_download(repo_id='" & SalamandraRepo & "', filename='" & SalamandraFileName & "', revision='" & SalamandraRevision & "', local_dir=r'" & destDir & "')""",
                        _toolsDir, timeoutMs:=7200000)
                Catch ex As Exception
                    AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"huggingface_hub path failed ({ex.Message}) — falling back to direct download")
                End Try
            End If

            If Not File.Exists(dest) Then
                ' Direct stream fallback (no resume — needs a link fast enough to
                ' finish 5.07 GB inside the client timeout).
                Await DownloadFileAsync(SalamandraModelUrl, dest, progress)
            End If
        End Function

        Public Function CheckLlamaServerAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "llama.cpp Server (Vulkan)",
                .DownloadUrl = LlamaServerReleaseUrl
            }
            ' Shared path helper (Controllers.ServerController) so the installer and
            ' the process host can never disagree about where llama-server.exe lives.
            If File.Exists(Controllers.ServerController.LlamaServerExePath()) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "b10242"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadLlamaServerAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim destDir = Path.GetDirectoryName(Controllers.ServerController.LlamaServerExePath())
            Dim zipPath = Path.Combine(_toolsDir, "llama-server-temp.zip")
            Try
                Await DownloadFileAsync(LlamaServerReleaseUrl, zipPath, progress)
                ' Own subdir (Piper pattern) — the zip carries ~30 DLLs that must not
                ' litter the app root.
                If Not Directory.Exists(destDir) Then Directory.CreateDirectory(destDir)
                ZipFile.ExtractToDirectory(zipPath, destDir, True)

                ' Hoist a nested top-level folder if the release layout ever changes
                ' (b10242 extracts flat; Piper precedent).
                HoistNestedDirectory(destDir, "llama-server.exe")

                SaveVersion("llama.cpp Server (Vulkan)", "b10242")
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  Piper TTS (offline speech synthesis)
        ' ──────────────────────────────────────────

        Private Shared ReadOnly PiperReleaseUrl As String =
            "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip"

        Private Function PiperDir() As String
            Return Path.Combine(_toolsDir, "tts-models", "piper")
        End Function

        Private Function PiperVoicesDir() As String
            Return Path.Combine(PiperDir(), "voices")
        End Function

        Private Function PiperExePath() As String
            Return Path.Combine(PiperDir(), "piper.exe")
        End Function

        Public Function CheckPiperAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "Piper TTS",
                .DownloadUrl = PiperReleaseUrl
            }
            If File.Exists(PiperExePath()) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "2023.11.14-2"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadPiperAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim ttsModelsDir = Path.Combine(_toolsDir, "tts-models")
            If Not Directory.Exists(ttsModelsDir) Then Directory.CreateDirectory(ttsModelsDir)

            Dim destDir As String = PiperDir()
            Dim zipPath = Path.Combine(_toolsDir, "piper-temp.zip")
            Try
                Await DownloadFileAsync(PiperReleaseUrl, zipPath, progress)

                ' Extract to tts-models/ — the zip may or may not contain a top-level directory
                If Not Directory.Exists(destDir) Then Directory.CreateDirectory(destDir)
                ZipFile.ExtractToDirectory(zipPath, destDir, True)

                ' If the zip had a subdirectory containing piper.exe, move contents up
                HoistNestedDirectory(destDir, "piper.exe")

                ' Create voices directory
                Dim vDir As String = PiperVoicesDir()
                If Not Directory.Exists(vDir) Then Directory.CreateDirectory(vDir)

                SaveVersion("Piper TTS", "2023.11.14-2")
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ''' <summary>
        ''' Downloads a Piper voice model for the given FLORES language prefix (e.g. "fra", "deu").
        ''' Downloads both the .onnx model and .onnx.json config from HuggingFace.
        ''' </summary>
        Public Async Function DownloadPiperVoiceAsync(floresLanguage As String,
                                                       progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim voicesDir = PiperVoicesDir()
            If Not Directory.Exists(voicesDir) Then Directory.CreateDirectory(voicesDir)

            Dim modelFile = PiperBackend.GetModelFileName(floresLanguage)
            If modelFile Is Nothing Then
                Throw New ArgumentException($"No Piper voice available for language: {floresLanguage}")
            End If

            Dim baseUrl = PiperBackend.GetModelDownloadUrl(floresLanguage)
            If baseUrl Is Nothing Then Return

            ' Download .onnx model file
            Dim onnxPath = Path.Combine(voicesDir, modelFile)
            If Not File.Exists(onnxPath) Then
                Await DownloadFileAsync($"{baseUrl}.onnx", onnxPath, progress)
            End If

            ' Download .onnx.json config file (required by piper)
            Dim jsonPath = onnxPath & ".json"
            If Not File.Exists(jsonPath) Then
                Await DownloadFileAsync($"{baseUrl}.onnx.json", jsonPath, Nothing)
            End If
        End Function

        ''' <summary>
        ''' Returns a list of FLORES language prefixes that have Piper voice models installed.
        ''' </summary>
        Public Function GetInstalledPiperVoices() As List(Of String)
            Dim installed As New List(Of String)()
            Dim voicesDir = PiperVoicesDir()
            If Not Directory.Exists(voicesDir) Then Return installed

            For Each kvp In PiperBackend.VoiceMap
                Dim modelFile = PiperBackend.GetModelFileName(kvp.Key)
                If modelFile IsNot Nothing AndAlso File.Exists(Path.Combine(voicesDir, modelFile)) Then
                    installed.Add(kvp.Key)
                End If
            Next
            Return installed
        End Function

        ''' <summary>
        ''' Returns all FLORES language prefixes that have Piper voices available for download.
        ''' </summary>
        Public Shared Function GetAvailablePiperVoices() As List(Of String)
            Return PiperBackend.VoiceMap.Keys.ToList()
        End Function

        ' ──────────────────────────────────────────
        '  MMS-TTS (Meta offline TTS — optional)
        ' ──────────────────────────────────────────

        Public Function CheckMmsTtsAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "MMS-TTS (optional)"
            }
            If MmsTtsBackend.CheckDepsInstalled() Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        ''' <summary>
        ''' Installs PyTorch (CPU-only, ~200 MB) and transformers for MMS-TTS.
        ''' Requires Python embedded to be installed first.
        ''' </summary>
        Public Async Function InstallMmsTtsDepsAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            If Not File.Exists(PythonExePath()) Then
                Throw New InvalidOperationException("Python embedded must be installed first")
            End If

            ' Install CPU-only PyTorch (~200 MB instead of ~2.5 GB with CUDA)
            Await RunProcessAsync(PythonExePath(),
                "-m pip install torch --index-url https://download.pytorch.org/whl/cpu --no-warn-script-location",
                _toolsDir, 600000)

            ' Install remaining deps (transformers, numpy, etc.)
            Dim mmsTtsReq = Path.Combine(_toolsDir, "mms-tts-server", "requirements.txt")
            If File.Exists(mmsTtsReq) Then
                Await RunProcessAsync(PythonExePath(),
                    $"-m pip install -r ""{mmsTtsReq}"" --no-warn-script-location",
                    _toolsDir, 600000)
            End If
        End Function

        ''' <summary>
        ''' Installs CometKiwi quality estimation: CPU-only PyTorch (shared with
        ''' MMS-TTS — skipped if already present), the unbabel-comet package, and
        ''' the license-gated wmt22-cometkiwi-da checkpoint from HuggingFace.
        ''' The HF token is passed via the child process environment (never on a
        ''' command line) and is only needed at install time.
        ''' </summary>
        Public Async Function InstallCometKiwiAsync(hfToken As String) As Task
            If Not File.Exists(PythonExePath()) Then
                Throw New InvalidOperationException("Python embedded must be installed first")
            End If
            If String.IsNullOrWhiteSpace(hfToken) Then
                Throw New InvalidOperationException("A HuggingFace token is required (the model is license-gated)")
            End If

            ' CPU-only PyTorch (~200 MB) — same wheel MMS-TTS uses; pip no-ops if present.
            Await RunProcessAsync(PythonExePath(),
                "-m pip install torch --index-url https://download.pytorch.org/whl/cpu --no-warn-script-location",
                _toolsDir, 600000)

            Dim qeReq = Path.Combine(_toolsDir, "qe-server", "requirements.txt")
            If File.Exists(qeReq) Then
                Await RunProcessAsync(PythonExePath(),
                    $"-m pip install -r ""{qeReq}"" --no-warn-script-location",
                    _toolsDir, 900000)
            End If

            ' Fetch the gated checkpoint into the app-local cache, then LOAD it
            ' once: load_from_checkpoint lazily pulls the encoder's tokenizer
            ' (a separate, ungated HF repo) — without this prefetch the first
            ' scoring run fails with "Unable to load vocabulary from file".
            ' The token and cache dir travel via environment variables.
            Dim cacheDir = Path.Combine(_toolsDir, "qe-model")
            Directory.CreateDirectory(cacheDir)
            Dim script = "import os; from comet import download_model, load_from_checkpoint; " &
                         "p = download_model('Unbabel/wmt22-cometkiwi-da'); " &
                         "m = load_from_checkpoint(p); " &
                         "print('MODEL_OK:' + p)"
            Await RunProcessAsync(PythonExePath(), $"-c ""{script}""", _toolsDir, 1800000,
                extraEnv:=New Dictionary(Of String, String) From {
                    {"HF_HOME", cacheDir},
                    {"HF_TOKEN", hfToken},
                    {"HUGGING_FACE_HUB_TOKEN", hfToken}
                })
        End Function

        ' ──────────────────────────────────────────
        '  whisper-server (Vulkan build for whisper.cpp)
        ' ──────────────────────────────────────────

        Private Function WhisperServerInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathWhisperServer)
        End Function

        Public Async Function CheckWhisperServerAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "whisper-server (Vulkan)"
            }
            Try
                If File.Exists(WhisperServerInstalledPath()) Then
                    state.InstalledVersion = GetSavedVersion("whisper-server (Vulkan)")
                    If String.IsNullOrEmpty(state.InstalledVersion) Then state.InstalledVersion = "installed"
                    state.Status = ToolStatus.Installed
                End If

                ' Vulkan build hosted on EveryTongue releases (built from whisper.cpp source with -DGGML_VULKAN=ON)
                ' whisper-server is versioned independently — search across recent releases
                Dim found = Await FindAssetAcrossReleasesAsync("LeapFreak/EveryTongue", "whisper-server-vulkan.*x64\.zip$")
                If found IsNot Nothing Then
                    state.LatestVersion = found.Value.TagName
                    state.DownloadUrl = found.Value.Url

                    If state.Status = ToolStatus.Installed Then
                        state.Status = CompareVersionTags(state.InstalledVersion, state.LatestVersion)
                    End If
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"whisper-server check failed: {ex.Message}")
                If state.Status = ToolStatus.Missing Then state.Status = ToolStatus.CheckFailed
            End Try
            Return state
        End Function

        Public Async Function DownloadWhisperServerAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            ' Download the Vulkan build ZIP from GitHub releases
            Dim zipPath = Path.Combine(_toolsDir, "whisper-server-vulkan.zip")
            Try
                Await DownloadFileAsync(url, zipPath, progress)
                ' Extract whisper-server.exe and required DLLs
                ExtractAllFromZip(zipPath, _toolsDir)
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  whisper-server-cuda (CUDA build for whisper.cpp — NVIDIA only)
        ' ──────────────────────────────────────────

        Private Function WhisperServerCudaInstalledPath() As String
            Dim vulkanDir = Path.GetDirectoryName(WhisperServerInstalledPath())
            If vulkanDir Is Nothing Then Return ""
            Return Path.Combine(vulkanDir, "whisper-server-cuda.exe")
        End Function

        Public Async Function CheckWhisperServerCudaAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "whisper-server (CUDA)"
            }
            Try
                ' "Installed" requires the exe AND its CUDA 13 runtime DLLs, so a
                ' partial deletion (DLLs removed, exe kept) is detected as Missing
                ' and offered for re-download instead of silently failing at runtime.
                Dim cudaDir = Path.GetDirectoryName(WhisperServerCudaInstalledPath())
                If File.Exists(WhisperServerCudaInstalledPath()) AndAlso
                   File.Exists(Path.Combine(cudaDir, "cublas64_13.dll")) AndAlso
                   File.Exists(Path.Combine(cudaDir, "cublasLt64_13.dll")) Then
                    state.InstalledVersion = GetSavedVersion("whisper-server (CUDA)")
                    If String.IsNullOrEmpty(state.InstalledVersion) Then state.InstalledVersion = "installed"
                    state.Status = ToolStatus.Installed
                End If

                ' CUDA build hosted on EveryTongue releases — versioned independently
                Dim found = Await FindAssetAcrossReleasesAsync("LeapFreak/EveryTongue", "whisper-server-cuda.*x64\.zip$")
                If found IsNot Nothing Then
                    state.LatestVersion = found.Value.TagName
                    state.DownloadUrl = found.Value.Url

                    If state.Status = ToolStatus.Installed Then
                        state.Status = CompareVersionTags(state.InstalledVersion, state.LatestVersion)
                    End If
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"whisper-server-cuda check failed: {ex.Message}")
                If state.Status = ToolStatus.Missing Then state.Status = ToolStatus.CheckFailed
            End Try
            Return state
        End Function

        Public Async Function DownloadWhisperServerCudaAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim zipPath = Path.Combine(_toolsDir, "whisper-server-cuda.zip")
            Try
                Await DownloadFileAsync(url, zipPath, progress)
                ExtractAllFromZip(zipPath, _toolsDir)
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  Whisper CLI + CUDA runtime — batch (Transcribe workspace) file
        '  transcription. The legacy "EveryTongue_Whisper" bundle holds
        '  whisper-cli.exe + whisper/ggml DLLs + the CUDA 12 runtime
        '  (cublas64_12.dll, cublasLt64_12.dll, cudart64_12.dll). It was only ever
        '  delivered by the in-app updater (which doesn't fire on a fresh install),
        '  so a clean machine had no whisper-cli and no cublas — this Download
        '  Manager entry fills that gap. NOTE: this is the CUDA build; a Vulkan-only
        '  whisper-cli bundle would be a smaller future asset for non-NVIDIA boxes.
        ' ──────────────────────────────────────────

        ''' <summary>The whisper-cli the app will actually run: the configured PathWhisper (like every
        ''' other tool here). Before 29 Nov 2026 this was hardcoded to the app root, so an install in the
        ''' legacy whisper\ subfolder - which PathWhisper and the run both use - showed as Missing.</summary>
        Private Function WhisperCliInstalledPath() As String
            Dim configured = AppConfig.ResolvePath(_config.PathWhisper)
            Return If(String.IsNullOrEmpty(configured), Path.Combine(_toolsDir, "whisper-cli.exe"), configured)
        End Function

        Public Async Function CheckWhisperCliAsync() As Task(Of ToolState)
            Dim state As New ToolState With {.Name = "Whisper CLI + CUDA runtime"}
            Try
                ' "Installed" requires the exe AND its CUDA 12 runtime DLLs (beside the exe,
                ' where Windows loads them from), so a deleted runtime is detected as Missing
                ' and re-downloadable.
                Dim exePath = WhisperCliInstalledPath()
                Dim exeDir = Path.GetDirectoryName(exePath)
                If File.Exists(exePath) AndAlso
                   File.Exists(Path.Combine(exeDir, "cublas64_12.dll")) AndAlso
                   File.Exists(Path.Combine(exeDir, "cublasLt64_12.dll")) AndAlso
                   File.Exists(Path.Combine(exeDir, "cudart64_12.dll")) Then
                    state.InstalledVersion = GetSavedVersion(state.Name)
                    If String.IsNullOrEmpty(state.InstalledVersion) Then state.InstalledVersion = "installed"
                    state.Status = ToolStatus.Installed
                End If
                Dim found = Await FindAssetAcrossReleasesAsync("LeapFreak/EveryTongue", "EveryTongue_Whisper.*\.zip$")
                If found IsNot Nothing Then
                    state.LatestVersion = found.Value.TagName
                    state.DownloadUrl = found.Value.Url
                    If state.Status = ToolStatus.Installed Then
                        state.Status = CompareVersionTags(state.InstalledVersion, state.LatestVersion)
                    End If
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"Whisper CLI check failed: {ex.Message}")
                If state.Status = ToolStatus.Missing Then state.Status = ToolStatus.CheckFailed
            End Try
            Return state
        End Function

        Public Async Function DownloadWhisperCliAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim zipPath = Path.Combine(_toolsDir, "whisper-cli-bundle.zip")
            Try
                Await DownloadFileAsync(url, zipPath, progress)
                ExtractAllFromZip(zipPath, _toolsDir)
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  AWS SDK (Amazon Translate) — optional managed DLLs, downloaded on demand
        ' ──────────────────────────────────────────

        ''' <summary>AWS SDK assemblies must sit beside EveryTongue.dll for the runtime to load them.</summary>
        Private Function AwsSdkInstalledPath() As String
            Return Path.Combine(_toolsDir, "AWSSDK.Translate.dll")
        End Function

        Public Async Function CheckAwsSdkAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "AWS SDK (Amazon Translate)"
            }
            Try
                If File.Exists(AwsSdkInstalledPath()) AndAlso
                   File.Exists(Path.Combine(_toolsDir, "AWSSDK.Core.dll")) Then
                    state.InstalledVersion = GetSavedVersion("AWS SDK (Amazon Translate)")
                    If String.IsNullOrEmpty(state.InstalledVersion) Then state.InstalledVersion = "installed"
                    state.Status = ToolStatus.Installed
                End If

                ' Hosted on EveryTongue releases as a small zip of the two managed DLLs.
                Dim found = Await FindAssetAcrossReleasesAsync("LeapFreak/EveryTongue", "aws-sdk.*\.zip$")
                If found IsNot Nothing Then
                    state.LatestVersion = found.Value.TagName
                    state.DownloadUrl = found.Value.Url
                    If state.Status = ToolStatus.Installed Then
                        state.Status = CompareVersionTags(state.InstalledVersion, state.LatestVersion)
                    End If
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"AWS SDK check failed: {ex.Message}")
                If state.Status = ToolStatus.Missing Then state.Status = ToolStatus.CheckFailed
            End Try
            Return state
        End Function

        Public Async Function DownloadAwsSdkAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim zipPath = Path.Combine(_toolsDir, "aws-sdk-temp.zip")
            Try
                Await DownloadFileAsync(url, zipPath, progress)
                ExtractAllFromZip(zipPath, _toolsDir)
            Finally
                If File.Exists(zipPath) Then File.Delete(zipPath)
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  SaT Sentence Segmentation (wtpsplit lib + model) — optional, on demand
        '  Zip contains sat-libs\ (wtpsplit + deps) and sat-cache\ (model weights);
        '  extracted to <app>\sat\ where live-server's sat_segmenter auto-discovers it.
        ' ──────────────────────────────────────────

        ''' <summary>Where the SaT runtime is installed: &lt;app&gt;\sat\ (live-server finds it at ..\sat\).</summary>
        Private Function SatInstalledDir() As String
            Return Path.Combine(_toolsDir, "sat")
        End Function

        Private Function SatInstalled() As Boolean
            Dim d = SatInstalledDir()
            Dim libs = Path.Combine(d, "sat-libs")
            Dim cache = Path.Combine(d, "sat-cache")
            Return Directory.Exists(libs) AndAlso Directory.Exists(cache) AndAlso
                   Directory.EnumerateFileSystemEntries(libs).Any() AndAlso
                   Directory.EnumerateFileSystemEntries(cache).Any()
        End Function

        ''' <summary>Downloaded via embedded Python (pip + HuggingFace), like the faster-whisper/NLLB models — no hosted asset needed.</summary>
        Public Function CheckSatModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {.Name = "SaT Sentence Segmentation", .DownloadUrl = ""}
            Try
                If SatInstalled() Then
                    state.Status = ToolStatus.UpToDate
                    state.InstalledVersion = "installed"
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"SaT model check failed: {ex.Message}")
                state.Status = ToolStatus.CheckFailed
            End Try
            Return Task.FromResult(state)
        End Function

        ''' <summary>
        ''' Installs the SaT runtime with the embedded Python: pip-installs wtpsplit
        ''' into an isolated target dir (torch/tokenizers/onnxruntime already in
        ''' python-embed are skipped by --target), then pulls the model from
        ''' HuggingFace by loading it once. No self-hosted release asset required.
        ''' </summary>
        Public Async Function DownloadSatModelAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim pythonPath = PythonExePath()
            If Not File.Exists(pythonPath) Then
                Throw New FileNotFoundException("Python not installed — install Python packages first")
            End If
            Dim libs = Path.Combine(SatInstalledDir(), "sat-libs")
            Dim cache = Path.Combine(SatInstalledDir(), "sat-cache")
            Directory.CreateDirectory(libs)
            Directory.CreateDirectory(cache)

            ' 1) wtpsplit + its missing pure-python deps into the isolated target.
            AppLogger.Log(LogEvents.DL_DOWNLOAD_START, "SaT: pip installing wtpsplit into " & libs)
            ' Pin the deps that matter to the tested combo: transformers 5.13.0, and
            ' tokenizers 0.22.2 (embedded's 0.23.1 is too new for transformers 5.13).
            Await RunProcessAsync(pythonPath, $"-m pip install --no-cache-dir --target ""{libs}"" wtpsplit==2.2.1 transformers==5.13.0 tokenizers==0.22.2", _toolsDir, 1800000)

            ' 2) Fetch the model weights into sat-cache by loading it once.
            AppLogger.Log(LogEvents.DL_DOWNLOAD_START, "SaT: downloading model sat-3l-sm from HuggingFace into " & cache)
            Dim script = "import sys,os; sys.path.insert(0, r'" & libs & "'); os.environ['HF_HOME']=r'" & cache & "'; from wtpsplit import SaT; SaT('sat-3l-sm'); print('SAT_OK')"
            Await RunProcessAsync(pythonPath, $"-c ""{script}""", _toolsDir, 1800000)

            If Not SatInstalled() Then
                Throw New InvalidOperationException("SaT install completed but files are missing — check the download log for pip/HuggingFace errors.")
            End If
        End Function

        ' ──────────────────────────────────────────
        '  Biblical Vocabulary (Speechmatics additional_vocab) — GENERATED on-device
        '  from the installed Bibles (no hosted asset), written to live-server\vocab\.
        ' ──────────────────────────────────────────

        Private Shared ReadOnly _bibleExts As String() = {".sqlite3", ".sqlite", ".db"}

        Private Function BiblicalVocabDir() As String
            Return Path.Combine(_toolsDir, "live-server", "vocab")
        End Function

        ''' <summary>The Bibles root: the configured path when it exists, else the app's Bibles folder (robust to stale config paths).</summary>
        Private Function BiblesRootDir() As String
            Dim configured = AppConfig.ResolvePath(_config.BiblesDirectory)
            If Not String.IsNullOrEmpty(configured) AndAlso Directory.Exists(configured) Then Return configured
            Return Path.Combine(_toolsDir, "Bibles")
        End Function

        Private Function LangCodesJsonPath() As String
            Return Path.Combine(_toolsDir, "wwwroot", "data", "language-codes.json")
        End Function

        Private Shared Function DirHasBible(dir As String) As Boolean
            Return Directory.Exists(dir) AndAlso Directory.EnumerateFiles(dir).Any(
                Function(f) _bibleExts.Any(Function(x) f.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
        End Function

        ''' <summary>True if ANY language has an installed Bible (so vocab can be generated).</summary>
        Public Function AnyBibleInstalled() As Boolean
            Dim root = BiblesRootDir()
            Return Directory.Exists(root) AndAlso Directory.EnumerateDirectories(root).Any(AddressOf DirHasBible)
        End Function

        ''' <summary>ISO 639-1 codes (es/ca/de/…) that already have a generated vocab list on disk.</summary>
        Public Function BiblicalVocabInstalledCodes() As List(Of String)
            Dim dir = BiblicalVocabDir()
            If Not Directory.Exists(dir) Then Return New List(Of String)
            Return Directory.EnumerateFiles(dir, "biblical-vocab-*.json").
                Select(Function(f) Path.GetFileNameWithoutExtension(f).Substring("biblical-vocab-".Length)).
                OrderBy(Function(c) c).ToList()
        End Function

        ''' <summary>Generate vocab lists from the installed Bibles for every language present. Returns build_vocab.py's per-language summary.</summary>
        Public Async Function GenerateBiblicalVocabAsync() As Task(Of String)
            Dim pythonPath = PythonExePath()
            If Not File.Exists(pythonPath) Then
                Throw New FileNotFoundException("Python not installed — install Python packages first")
            End If
            Dim script = Path.Combine(BiblicalVocabDir(), "build_vocab.py")
            If Not File.Exists(script) Then
                Throw New FileNotFoundException("build_vocab.py not found — reinstall the app", script)
            End If
            Directory.CreateDirectory(BiblicalVocabDir())
            ' build_vocab.py maps Bible-dir (ISO 639-3) → session code (ISO 639-1) using
            ' the app's canonical language-codes.json (passed explicitly).
            Dim args = $"""{script}"" ""{BiblesRootDir()}"" ""{BiblicalVocabDir()}"" ""{LangCodesJsonPath()}"""
            Dim output = Await RunProcessCaptureAsync(pythonPath, args, _toolsDir, 300000)
            AppLogger.Log(LogEvents.DL_DOWNLOAD_DONE,
                $"Biblical vocab generated: {output.Replace(vbCrLf, " ").Replace(vbLf, " ").Trim()}")
            Return output
        End Function

        ''' <summary>
        ''' Extract people/place name candidates from a sermon-notes file for the
        ''' Service Names dialog. notes_names.py handles pdf/docx/odt/pages/rtf/txt
        ''' with document-derived (never static per-language) heuristics.
        ''' </summary>
        Public Async Function ExtractNotesNamesAsync(notesPath As String) As Task(Of List(Of String))
            Dim pythonPath = PythonExePath()
            If Not File.Exists(pythonPath) Then
                Throw New FileNotFoundException("Python not installed — install Python packages first")
            End If
            Dim script = Path.Combine(BiblicalVocabDir(), "notes_names.py")
            If Not File.Exists(script) Then
                Throw New FileNotFoundException("notes_names.py not found — reinstall the app", script)
            End If
            Dim output = Await RunProcessCaptureAsync(pythonPath, $"""{script}"" ""{notesPath}""", _toolsDir, 60000)
            Dim names As New List(Of String)
            Using doc = JsonDocument.Parse(output)
                Dim err As JsonElement = Nothing
                If doc.RootElement.TryGetProperty("error", err) Then
                    Throw New InvalidOperationException(err.GetString())
                End If
                Dim arr As JsonElement = Nothing
                If doc.RootElement.TryGetProperty("names", arr) AndAlso arr.ValueKind = JsonValueKind.Array Then
                    For Each el In arr.EnumerateArray()
                        Dim v = el.GetString()
                        If Not String.IsNullOrWhiteSpace(v) Then names.Add(v.Trim())
                    Next
                End If
            End Using
            Return names
        End Function

        ' ──────────────────────────────────────────
        '  GGML Whisper Model (for whisper.cpp)
        ' ──────────────────────────────────────────

        Private Function GgmlModelInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathWhisperCppModel)
        End Function

        Public Function CheckGgmlModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "GGML Whisper Model",
                .DownloadUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3.bin"
            }
            If File.Exists(GgmlModelInstalledPath()) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadGgmlModelAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim destPath = Path.Combine(_toolsDir, "ggml-large-v3.bin")
            Await DownloadFileAsync(url, destPath, progress)
        End Function

        ' ──────────────────────────────────────────
        '  faster-whisper CTranslate2 Model
        ' ──────────────────────────────────────────

        Private Function FasterWhisperModelInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathFasterWhisperModel)
        End Function

        Public Function CheckFasterWhisperModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "faster-whisper Model",
                .DownloadUrl = ""
            }
            Dim modelDir = FasterWhisperModelInstalledPath()
            ' Check for model.bin + vocabulary file (vocabulary.json or vocabulary.txt)
            If IO.Directory.Exists(modelDir) AndAlso
               File.Exists(Path.Combine(modelDir, "model.bin")) AndAlso
               (File.Exists(Path.Combine(modelDir, "vocabulary.json")) OrElse
                File.Exists(Path.Combine(modelDir, "vocabulary.txt"))) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        ''' <summary>
        ''' Downloads the faster-whisper model using faster-whisper's own download_model(),
        ''' which delegates to huggingface_hub.snapshot_download with integrity checks.
        ''' </summary>
        Public Async Function DownloadFasterWhisperModelAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim modelDir = FasterWhisperModelInstalledPath()
            Dim pythonPath = PythonExePath()
            If Not File.Exists(pythonPath) Then
                Throw New FileNotFoundException("Python not installed — install Python packages first")
            End If

            ' Use faster-whisper's built-in downloader (handles partial downloads, integrity, correct file list)
            Dim script = $"from faster_whisper.utils import download_model; download_model('large-v3', output_dir=r'{modelDir}')"
            Await RunProcessAsync(pythonPath, $"-c ""{script}""", _toolsDir, 1200000)
        End Function

        ' ──────────────────────────────────────────
        '  Silero VAD Model (for whisper-server built-in VAD)
        ' ──────────────────────────────────────────

        Private Function SileroVadModelInstalledPath() As String
            Return AppConfig.ResolvePath(_config.PathSileroVadModel)
        End Function

        Public Function CheckSileroVadModelAsync() As Task(Of ToolState)
            Dim state As New ToolState With {
                .Name = "Silero VAD Model",
                .DownloadUrl = "https://huggingface.co/ggml-org/whisper-vad/resolve/main/ggml-silero-v6.2.0.bin"
            }
            If File.Exists(SileroVadModelInstalledPath()) Then
                state.Status = ToolStatus.UpToDate
                state.InstalledVersion = "installed"
            End If
            Return Task.FromResult(state)
        End Function

        Public Async Function DownloadSileroVadModelAsync(url As String, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            Dim destPath = Path.Combine(_toolsDir, "ggml-silero-v6.2.0.bin")
            Await DownloadFileAsync(url, destPath, progress)
        End Function

        ' ──────────────────────────────────────────
        '  Download a tool by name
        ' ──────────────────────────────────────────

        ''' <summary>
        ''' Ensures Python embedded + all pip packages are installed.
        ''' Called automatically after downloading tools — not shown as a separate item to the user.
        ''' </summary>
        Public Async Function EnsurePythonReadyAsync(progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            If Not File.Exists(PythonExePath()) Then
                Await DownloadPythonEmbedAsync(progress)
            End If
            If Not CheckPythonDepsInstalled() Then
                Await Task.Run(Function() InstallPythonDepsAsync(Nothing))
            End If
        End Function

        Public Async Function DownloadToolAsync(state As ToolState, progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            AppLogger.Log(LogEvents.DL_DOWNLOAD_START, $"Starting download: {state.Name} (Status={state.Status}, URL={state.DownloadUrl})")
            Try
                Select Case state.Name
                    Case "yt-dlp"
                        Await DownloadYtDlpAsync(state.DownloadUrl, progress)
                    Case "FFmpeg"
                        Await DownloadFfmpegAsync(state.DownloadUrl, progress)
                    Case "Whisper Model (ggml-large-v3)"
                        Await DownloadModelAsync(state.DownloadUrl, progress)
                    Case "Subtitle Edit"
                        Await DownloadSubtitleEditAsync(state.DownloadUrl, progress)
                    Case "NLLB Translation Model"
                        Await DownloadNllbModelAsync(progress)
                    Case "NLLB 3.3B Translation Model"
                        Await DownloadNllb33bModelAsync(progress)
                    Case "Salamandra Translation Model"
                        Await DownloadSalamandraModelAsync(progress)
                    Case "llama.cpp Server (Vulkan)"
                        Await DownloadLlamaServerAsync(progress)
                    Case "Piper TTS"
                        Await DownloadPiperAsync(progress)
                    Case "whisper-server (Vulkan)"
                        Await DownloadWhisperServerAsync(state.DownloadUrl, progress)
                    Case "whisper-server (CUDA)"
                        Await DownloadWhisperServerCudaAsync(state.DownloadUrl, progress)
                    Case "GGML Whisper Model"
                        Await DownloadGgmlModelAsync(state.DownloadUrl, progress)
                    Case "faster-whisper Model"
                        Await DownloadFasterWhisperModelAsync(progress)
                    Case "Silero VAD Model"
                        Await DownloadSileroVadModelAsync(state.DownloadUrl, progress)
                    Case "AWS SDK (Amazon Translate)"
                        Await DownloadAwsSdkAsync(state.DownloadUrl, progress)
                    Case "Whisper CLI + CUDA runtime"
                        Await DownloadWhisperCliAsync(state.DownloadUrl, progress)
                    Case "SaT Sentence Segmentation"
                        Await DownloadSatModelAsync(progress)
                    Case Else
                        AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"Unknown tool name: '{state.Name}' — no download handler")
                End Select

                AppLogger.Log(LogEvents.DL_DOWNLOAD_DONE, $"Completed: {state.Name}")

                ' Save the downloaded version
                If Not String.IsNullOrEmpty(state.LatestVersion) Then
                    SaveVersion(state.Name, state.LatestVersion)
                End If
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"FAILED: {state.Name} — {ex.GetType().Name}: {ex.Message}")
                Throw
            End Try
        End Function

        ' ──────────────────────────────────────────
        '  Version comparison
        ' ──────────────────────────────────────────

        Private Shared Function CompareVersionTags(installed As String, latest As String) As ToolStatus
            If String.IsNullOrEmpty(installed) OrElse installed = "unknown" Then
                Return ToolStatus.UpdateAvailable
            End If
            If String.IsNullOrEmpty(latest) Then
                Return ToolStatus.UpToDate
            End If
            ' Normalize: strip leading v, trim whitespace
            Dim a = installed.Trim().TrimStart("v"c, "V"c)
            Dim b = latest.Trim().TrimStart("v"c, "V"c)
            ' Exact match
            If a = b Then Return ToolStatus.UpToDate
            ' Try semver comparison
            Dim vA As Version = Nothing
            Dim vB As Version = Nothing
            If Version.TryParse(a, vA) AndAlso Version.TryParse(b, vB) Then
                Return If(vB > vA, ToolStatus.UpdateAvailable, ToolStatus.UpToDate)
            End If
            ' If only one side parses, or neither parses, and they don't match,
            ' default to UpToDate to avoid false update prompts
            Return ToolStatus.UpToDate
        End Function

        ' ──────────────────────────────────────────
        '  GitHub API helpers
        ' ──────────────────────────────────────────

        Private Structure ReleaseInfo
            Public TagName As String
            Public Assets As List(Of (Name As String, Url As String))
        End Structure

        ''' <summary>
        ''' Latest release of a repo plus the URL of the first asset that matches
        ''' the pattern. Rolling releases (FFmpeg-Builds "latest") are deleted and
        ''' re-uploaded daily; a response taken mid-upload has no matching asset,
        ''' and the cache would replay that gap for the whole TTL (6 Dec 2026:
        ''' FFmpeg "No download URL" for 70 minutes on a fresh install). On a miss,
        ''' fetch once more past the cache before giving up.
        ''' </summary>
        Private Shared Async Function FindLatestAssetAsync(repo As String, pattern As String) As Task(Of (TagName As String, Url As String)?)
            Dim release = Await GetLatestReleaseAsync(repo, refresh:=False)
            If release Is Nothing Then Return Nothing
            Dim url = FindAsset(release.Value.Assets, pattern)
            If String.IsNullOrEmpty(url) Then
                Dim fresh = Await GetLatestReleaseAsync(repo, refresh:=True)
                If fresh IsNot Nothing Then
                    release = fresh
                    url = FindAsset(release.Value.Assets, pattern)
                End If
                If String.IsNullOrEmpty(url) Then
                    AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"{repo} {release.Value.TagName}: no asset matches '{pattern}' ({release.Value.Assets.Count} assets)")
                End If
            End If
            Return (release.Value.TagName, url)
        End Function

        Private Shared Async Function GetLatestReleaseAsync(repo As String, refresh As Boolean) As Task(Of ReleaseInfo?)
            ' Routed through the persisted cache — this path used to bypass it, so
            ' every yt-dlp/FFmpeg/Subtitle-Edit check was a fresh GitHub API call.
            Dim url = $"https://api.github.com/repos/{repo}/releases/latest"
            Dim json = Await GetReleaseListJsonAsync(url, refresh)
            If String.IsNullOrEmpty(json) Then Return Nothing

            Using doc = JsonDocument.Parse(json)
                Dim root = doc.RootElement
                Dim tagName = root.GetProperty("tag_name").GetString()
                Dim assets As New List(Of (Name As String, Url As String))

                For Each asset In root.GetProperty("assets").EnumerateArray()
                    Dim assetName = asset.GetProperty("name").GetString()
                    Dim assetUrl = asset.GetProperty("browser_download_url").GetString()
                    assets.Add((assetName, assetUrl))
                Next

                Return New ReleaseInfo With {
                    .TagName = tagName,
                    .Assets = assets
                }
            End Using
        End Function

        Private Shared Function FindAsset(assets As List(Of (Name As String, Url As String)), pattern As String) As String
            Dim match = assets.FirstOrDefault(Function(a) Regex.IsMatch(a.Name, pattern, RegexOptions.IgnoreCase))
            Return match.Url
        End Function

        ''' <summary>
        ''' Fetch a GitHub releases-list JSON with a short cache. Within the TTL,
        ''' repeated lookups against the same endpoint reuse one response (several
        ''' tool checks share it per refresh). If the fetch fails or is rate-limited
        ''' (HTTP 403), any cached copy — even stale — is reused so a burst of checks
        ''' survives the anonymous 60/hour budget.
        ''' refresh=True (an expected asset was missing from the cached copy) skips
        ''' the TTL, but only when the cached copy is older than
        ''' _releaseRefreshMinAge, so a burst of checks costs one extra call at most.
        ''' </summary>
        Private Shared Async Function GetReleaseListJsonAsync(url As String, refresh As Boolean) As Task(Of String)
            SyncLock _releaseListCacheLock
                EnsureReleaseCacheLoaded()
                Dim hit As (FetchedUtc As DateTime, Json As String) = Nothing
                If _releaseListCache.TryGetValue(url, hit) Then
                    Dim age = DateTime.UtcNow - hit.FetchedUtc
                    Dim maxAge = If(refresh, _releaseRefreshMinAge, _releaseListTtl)
                    If age < maxAge Then Return hit.Json
                End If
            End SyncLock

            Try
                Dim response = Await _client.GetAsync(url)
                ' Follow a moved-repo redirect (kept from the old GetLatestReleaseAsync path).
                If response.StatusCode = Net.HttpStatusCode.MovedPermanently Then
                    Dim redirectUrl = response.Headers.Location?.ToString()
                    If Not String.IsNullOrEmpty(redirectUrl) Then response = Await _client.GetAsync(redirectUrl)
                End If
                If response.IsSuccessStatusCode Then
                    Dim json = Await response.Content.ReadAsStringAsync()
                    SyncLock _releaseListCacheLock
                        _releaseListCache(url) = (DateTime.UtcNow, json)
                        SaveReleaseCache()
                    End SyncLock
                    Return json
                End If
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"GitHub releases fetch failed ({CInt(response.StatusCode)}) — using cached copy if available")
            Catch ex As Exception
                AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"GitHub releases fetch error: {ex.Message} — using cached copy if available")
            End Try

            ' Failed (e.g. 403 rate limit) — fall back to any cached copy, even stale.
            SyncLock _releaseListCacheLock
                Dim stale As (FetchedUtc As DateTime, Json As String) = Nothing
                If _releaseListCache.TryGetValue(url, stale) Then Return stale.Json
            End SyncLock
            Return Nothing
        End Function

        ''' <summary>
        ''' Searches recent releases for an asset matching the pattern.
        ''' Used for assets like whisper-server that are versioned independently
        ''' and may not be attached to every release. On a miss in the cached copy,
        ''' fetches once more past the cache (see FindLatestAssetAsync).
        ''' </summary>
        Private Shared Async Function FindAssetAcrossReleasesAsync(repo As String, pattern As String) As Task(Of (Url As String, TagName As String)?)
            ' per_page=100 (GitHub max): component binaries (whisper-server, etc.)
            ' may live on an OLD release far behind the most-recent few, so a small
            ' window would miss them once many app releases have been published.
            Dim url = $"https://api.github.com/repos/{repo}/releases?per_page=100"
            Dim found = FindAssetInReleaseList(Await GetReleaseListJsonAsync(url, refresh:=False), pattern)
            If found Is Nothing Then
                found = FindAssetInReleaseList(Await GetReleaseListJsonAsync(url, refresh:=True), pattern)
                If found Is Nothing Then AppLogger.Log(LogEvents.DL_CHECK_RESULT, $"{repo}: no release asset matches '{pattern}'")
            End If
            Return found
        End Function

        Private Shared Function FindAssetInReleaseList(json As String, pattern As String) As (Url As String, TagName As String)?
            If String.IsNullOrEmpty(json) Then Return Nothing

            Using doc = JsonDocument.Parse(json)
                For Each release In doc.RootElement.EnumerateArray()
                    Dim tagName = release.GetProperty("tag_name").GetString()
                    For Each asset In release.GetProperty("assets").EnumerateArray()
                        Dim assetName = asset.GetProperty("name").GetString()
                        If Regex.IsMatch(assetName, pattern, RegexOptions.IgnoreCase) Then
                            Return (asset.GetProperty("browser_download_url").GetString(), tagName)
                        End If
                    Next
                Next
            End Using
            Return Nothing
        End Function

        ' ──────────────────────────────────────────
        '  Download / Extract helpers
        ' ──────────────────────────────────────────

        Private Shared Async Function DownloadFileAsync(url As String, destPath As String,
                                                        progress As IProgress(Of (downloaded As Long, total As Long))) As Task
            ' Clear message when a release asset couldn't be resolved (e.g. upstream
            ' renamed it) instead of the opaque "invalid request URI" from HttpClient.
            If String.IsNullOrWhiteSpace(url) Then
                Throw New InvalidOperationException("No download URL available — the release asset couldn't be found (its name may have changed upstream).")
            End If
            Using response = Await _downloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                response.EnsureSuccessStatusCode()
                Dim totalBytes = response.Content.Headers.ContentLength.GetValueOrDefault(-1)

                Using contentStream = Await response.Content.ReadAsStreamAsync(),
                      fileStream As New FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, True)

                    Dim buffer(81919) As Byte
                    Dim totalRead As Long = 0
                    Dim bytesRead As Integer

                    Do
                        bytesRead = Await contentStream.ReadAsync(buffer, 0, buffer.Length)
                        If bytesRead > 0 Then
                            Await fileStream.WriteAsync(buffer, 0, bytesRead)
                            totalRead += bytesRead
                            progress?.Report((totalRead, totalBytes))
                        End If
                    Loop While bytesRead > 0
                End Using
            End Using
            AppLogger.Log(LogEvents.DL_INSTALL, $"Downloaded {Path.GetFileName(destPath)} ({url})")
        End Function

        Private Shared Sub ExtractFilesFromZip(zipPath As String, fileNames As String(), destDir As String)
            Using archive = ZipFile.OpenRead(zipPath)
                For Each entry In archive.Entries
                    Dim name = Path.GetFileName(entry.FullName)
                    If fileNames.Any(Function(f) f.Equals(name, StringComparison.OrdinalIgnoreCase)) Then
                        Dim destPath = Path.Combine(destDir, name)
                        entry.ExtractToFile(destPath, overwrite:=True)
                    End If
                Next
            End Using
        End Sub

        Private Shared Sub ExtractAllFromZip(zipPath As String, destDir As String)
            Using archive = ZipFile.OpenRead(zipPath)
                For Each entry In archive.Entries
                    ' Skip directories
                    If String.IsNullOrEmpty(entry.Name) Then Continue For
                    Dim destPath = Path.Combine(destDir, entry.Name)
                    entry.ExtractToFile(destPath, overwrite:=True)
                Next
            End Using
        End Sub

        Private Shared Async Function GetProcessOutputAsync(exePath As String, args As String,
                                                            Optional timeoutMs As Integer = 10000) As Task(Of String)
            Dim psi As New Diagnostics.ProcessStartInfo With {
                .FileName = exePath,
                .Arguments = args,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .UseShellExecute = False,
                .CreateNoWindow = True
            }
            Using proc = Diagnostics.Process.Start(psi)
                Using cts As New Threading.CancellationTokenSource(timeoutMs)
                    Try
                        Dim stdoutTask = proc.StandardOutput.ReadToEndAsync()
                        Dim stderrTask = proc.StandardError.ReadToEndAsync()
                        Await proc.WaitForExitAsync(cts.Token)
                        Dim stdout = Await stdoutTask
                        Dim stderr = Await stderrTask
                        ' Return stdout if it has content, otherwise stderr
                        Dim result = If(String.IsNullOrWhiteSpace(stdout), stderr, stdout)
                        Return result.Trim()
                    Catch ex As OperationCanceledException
                        ' Timeout — the process is killed (kill failure logged inline), empty output returned.
                        Try : proc.Kill() : Catch killEx As Exception : AppLogger.Log(LogEvents.DL_DOWNLOAD_ERROR, $"Failed to kill timed-out process: {killEx.Message}") : End Try
                        Return ""
                    End Try
                End Using
            End Using
        End Function

    End Class
End Namespace
