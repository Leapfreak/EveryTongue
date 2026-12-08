Imports System.Net.WebSockets
Imports System.Text.Json
Imports System.Threading
Imports Microsoft.AspNetCore.Builder
Imports Microsoft.AspNetCore.Http
Imports Microsoft.AspNetCore.Routing
Imports Microsoft.Extensions.DependencyInjection
Imports EveryTongue.Models
Imports EveryTongue.Services.Broadcast
Imports EveryTongue.Services.Infrastructure

Namespace Server

    ''' <summary>
    ''' Audio broadcast for listeners (AUDIO_BROADCAST_PLAN.md) — standalone, no rooms.
    '''   GET  /listen                  permanent link (intranet buttons) → /listen.html
    '''   GET  /api/broadcast           public state for the phone page and the lobby
    '''   WS   /ws/listen               listener audio (own socket, never the subtitle /ws)
    '''   GET  /api/broadcast/admin     admin: source, presets, dials, devices (PIN)
    '''   POST /api/broadcast/admin     admin: change source / preset / dials (PIN), live
    '''   GET  /api/broadcast/meters    admin: meters; keeps capture on while shown (PIN)
    '''   WS   /ws/broadcast-source     admin: a browser sends its microphone (PIN)
    ''' Admin calls use the same PIN gate as /api/settings (open only before a PIN is set).
    ''' </summary>
    Partial Public Module EndpointRegistration

        ''' <summary>Guards AppConfig.AudioBroadcast edits from concurrent admin requests.</summary>
        Private ReadOnly _broadcastLock As New Object()

        Private Sub MapBroadcastEndpoints(app As IEndpointRouteBuilder)

            app.MapGet("/listen", Function() Results.Redirect("/listen.html"))

            app.MapGet("/api/broadcast", Function(context As HttpContext) As IResult
                context.Response.Headers.CacheControl = "no-store"
                Dim svc = context.RequestServices.GetRequiredService(Of AudioBroadcastService)()
                Dim cfg = svc.Config
                Dim s = cfg.ActiveSettings()
                Return Results.Json(New With {
                    .available = svc.Available,
                    .name = If(cfg.Name, ""),
                    .sampleRate = svc.OutputRate,
                    .listeners = svc.ListenerCount,
                    .receiving = svc.Receiving,
                    .jitterMinMs = s.JitterMinMs,
                    .jitterMaxMs = s.JitterMaxMs})
            End Function)

            ' Diagnostic line from a /listen phone into the server log (the SLOG pattern:
            ' never ask the user to open browser dev tools). Plain text, capped.
            app.MapPost("/api/broadcast/client-log", Async Function(context As HttpContext) As Task
                Dim text As String
                Using reader As New IO.StreamReader(context.Request.Body)
                    Dim buf(399) As Char
                    Dim n = Await reader.ReadBlockAsync(buf, 0, buf.Length)
                    text = New String(buf, 0, n)
                End Using
                text = New String(text.Where(Function(c) Not Char.IsControl(c)).ToArray())
                Dim remote = If(context.Connection.RemoteIpAddress?.ToString(), "?")
                AppLogger.Log(LogEvents.BCAST_CLIENT_REPORT, $"Audio broadcast: phone {remote}: {text}")
                context.Response.StatusCode = 204
            End Function)

            app.Map("/ws/listen", Async Function(context As HttpContext) As Task
                If Not context.WebSockets.IsWebSocketRequest Then
                    context.Response.StatusCode = 400
                    Return
                End If
                Dim svc = context.RequestServices.GetRequiredService(Of AudioBroadcastService)()
                ' Admin override of the feedback-loop block (headphones on the source device, tests).
                Dim allowSameDevice = context.Request.Query("allowSameDevice").ToString() = "1"
                If allowSameDevice AndAlso Not SettingsPinOk(context, context.Request.Query("pin").ToString()) Then
                    context.Response.StatusCode = 403
                    Return
                End If
                Using ws = Await context.WebSockets.AcceptWebSocketAsync()
                    Using cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted)
                        Dim sink As New WebSocketBroadcastSink(ws)
                        Dim remote = If(context.Connection.RemoteIpAddress?.ToString(), "?")
                        Dim pump = svc.RunListenerAsync(sink, remote, cts.Token, allowSameDevice)
                        ' Listeners send only delay pings (answered through the audio queue);
                        ' reading also notices the close.
                        Dim reader = ReceiveUntilCloseAsync(ws, Nothing, cts.Token,
                                                            Sub(text) svc.HandleListenerText(sink, text))
                        Dim first = Await Task.WhenAny(pump, reader)
                        ' The server ended the listener (refused, stopped): send a proper close
                        ' frame BEFORE cancelling the read — cancelling a pending ReceiveAsync
                        ' aborts the socket and the phone sees an abnormal close (1006).
                        If first Is pump Then Await CloseQuietlyAsync(ws)
                        cts.Cancel()
                        Await ObserveAsync(pump, "listener send")
                        Await ObserveAsync(reader, "listener receive")
                        Await CloseQuietlyAsync(ws)
                    End Using
                End Using
            End Function)

            app.Map("/ws/broadcast-source", Async Function(context As HttpContext) As Task
                If Not context.WebSockets.IsWebSocketRequest Then
                    context.Response.StatusCode = 400
                    Return
                End If
                If Not SettingsPinOk(context, context.Request.Query("pin").ToString()) Then
                    context.Response.StatusCode = 403
                    Return
                End If
                Dim svc = context.RequestServices.GetRequiredService(Of AudioBroadcastService)()
                Using ws = Await context.WebSockets.AcceptWebSocketAsync()
                    Dim sink As New WebSocketBroadcastSink(ws)
                    svc.AttachWebMicSender(sink, context.Connection.RemoteIpAddress?.ToString())
                    Try
                        Await ObserveAsync(ReceiveUntilCloseAsync(ws,
                            Sub(data, count) svc.PushWebMicPcm(sink, data, count), context.RequestAborted), "web microphone receive")
                    Finally
                        svc.DetachWebMicSender(sink)
                    End Try
                    Await CloseQuietlyAsync(ws)
                End Using
            End Function)

            app.MapGet("/api/broadcast/admin", Function(context As HttpContext) As IResult
                If Not SettingsPinOk(context, context.Request.Query("pin").ToString()) Then
                    Return Results.Json(New With {.error = "invalid pin", .errorCode = "invalidPin"}, statusCode:=403)
                End If
                Dim svc = context.RequestServices.GetRequiredService(Of AudioBroadcastService)()
                SyncLock _broadcastLock
                    Return Results.Json(BroadcastAdminPayload(svc))
                End SyncLock
            End Function)

            app.MapGet("/api/broadcast/meters", Function(context As HttpContext) As IResult
                context.Response.Headers.CacheControl = "no-store"
                If Not SettingsPinOk(context, context.Request.Query("pin").ToString()) Then
                    Return Results.Json(New With {.error = "invalid pin", .errorCode = "invalidPin"}, statusCode:=403)
                End If
                Dim svc = context.RequestServices.GetRequiredService(Of AudioBroadcastService)()
                Dim m = svc.ReadMetersAndMonitor()
                Return Results.Json(New With {
                    .inputPeakDb = Math.Round(m.InputPeakDb, 1),
                    .outputPeakDb = Math.Round(m.OutputPeakDb, 1),
                    .gainReductionDb = Math.Round(m.GainReductionDb, 1),
                    .gateOpen = m.GateOpen,
                    .feedbackGuardActive = m.FeedbackGuardActive,
                    .feedbackGuardCount = m.FeedbackGuardCount,
                    .listeners = svc.ListenerCount,
                    .receiving = svc.Receiving,
                    .captureError = svc.CaptureError,
                    .webMicConnected = svc.WebMicConnected})
            End Function)

            ' Async + direct response writes (the VB As Task(Of IResult) footgun — see CLAUDE.md).
            app.MapPost("/api/broadcast/admin", Async Function(context As HttpContext) As Task
                Dim svc = context.RequestServices.GetRequiredService(Of AudioBroadcastService)()
                Dim cfgRoot = SettingsConfigProvider?.Invoke()
                If cfgRoot Is Nothing Then
                    context.Response.StatusCode = 503
                    Await context.Response.WriteAsJsonAsync(New With {.error = "settings not available", .errorCode = "settingsUnavailable"})
                    Return
                End If
                Dim doc As JsonDocument = Nothing
                Try
                    doc = Await JsonDocument.ParseAsync(context.Request.Body)
                Catch ex As JsonException
                    AppLogger.Log(LogEvents.SERVER_ERROR, $"/api/broadcast/admin: malformed request body ({ex.Message})")
                End Try
                If doc Is Nothing OrElse doc.RootElement.ValueKind <> JsonValueKind.Object Then
                    context.Response.StatusCode = 400
                    Await context.Response.WriteAsJsonAsync(New With {.error = "Invalid request", .errorCode = "invalidRequest"})
                    Return
                End If
                Using doc
                    Dim root = doc.RootElement
                    If Not SettingsPinOk(context, JsonStr(root, "pin")) Then
                        context.Response.StatusCode = 403
                        Await context.Response.WriteAsJsonAsync(New With {.error = "invalid pin", .errorCode = "invalidPin"})
                        Return
                    End If
                    Dim errorCode As String = Nothing
                    Dim payload As Object
                    SyncLock _broadcastLock
                        Dim changes As New List(Of String)
                        errorCode = ApplyBroadcastChanges(cfgRoot.AudioBroadcast, root, svc.SoundCardSupported, svc.LoopbackSupported, changes)
                        If errorCode Is Nothing AndAlso changes.Count > 0 Then
                            svc.ApplyConfig()
                            SettingsSaveHandler?.Invoke()
                            AppLogger.Log(LogEvents.BCAST_SETTINGS_CHANGED, "Audio broadcast settings: " & String.Join(", ", changes))
                        End If
                        payload = BroadcastAdminPayload(svc)
                    End SyncLock
                    If errorCode IsNot Nothing Then
                        context.Response.StatusCode = 400
                        Await context.Response.WriteAsJsonAsync(New With {.error = errorCode, .errorCode = errorCode})
                        Return
                    End If
                    Await context.Response.WriteAsJsonAsync(payload)
                End Using
            End Function)
        End Sub

        ''' <summary>Applies one admin request to the broadcast config. Returns an error
        ''' code, or Nothing on success; lists what changed (for the log).</summary>
        Friend Function ApplyBroadcastChanges(cfg As AudioBroadcastConfig, root As JsonElement,
                                              soundCardSupported As Boolean, loopbackSupported As Boolean,
                                              changes As List(Of String)) As String
            cfg.EnsureDefaults()

            Dim srcText = JsonStr(root, "source")
            If srcText IsNot Nothing Then
                Dim src As BroadcastSourceKind
                If Not [Enum].TryParse(srcText, True, src) OrElse Not [Enum].IsDefined(src) Then Return "invalidSource"
                If src = BroadcastSourceKind.SoundCard AndAlso Not soundCardSupported Then Return "soundCardUnsupported"
                If src = BroadcastSourceKind.ComputerSound AndAlso Not loopbackSupported Then Return "soundCardUnsupported"
                If src <> cfg.Source Then cfg.Source = src : changes.Add($"source={src}")
            End If
            Dim device = JsonStr(root, "deviceName")
            If device IsNot Nothing AndAlso device.Trim() <> If(cfg.DeviceName, "") Then
                cfg.DeviceName = device.Trim() : changes.Add($"device='{cfg.DeviceName}'")
            End If
            Dim name = JsonStr(root, "name")
            If name IsNot Nothing AndAlso name.Trim() <> If(cfg.Name, "") Then
                cfg.Name = name.Trim() : changes.Add($"name='{cfg.Name}'")
            End If

            Dim deleteId = JsonStr(root, "deletePreset")
            If deleteId IsNot Nothing Then
                Dim p = cfg.FindPreset(deleteId)
                If p Is Nothing OrElse p.IsBuiltIn Then Return "invalidPreset"
                cfg.Presets.Remove(p)
                If cfg.ActivePreset = deleteId Then cfg.ActivePreset = BroadcastSoundPreset.SpeechId
                changes.Add($"deleted preset '{p.Name}'")
            End If
            Dim resetId = JsonStr(root, "resetPreset")
            If resetId IsNot Nothing Then
                Dim p = cfg.FindPreset(resetId)
                If p Is Nothing OrElse Not p.IsBuiltIn Then Return "invalidPreset"
                p.Settings = If(resetId = BroadcastSoundPreset.MusicId, BroadcastSoundPreset.CreateMusic(), BroadcastSoundPreset.CreateSpeech()).Settings
                changes.Add($"reset preset {resetId}")
            End If
            Dim active = JsonStr(root, "activePreset")
            If active IsNot Nothing AndAlso active <> cfg.ActivePreset Then
                If cfg.FindPreset(active) Is Nothing Then Return "invalidPreset"
                cfg.ActivePreset = active : changes.Add($"preset={active}")
            End If

            ' Dials edit the ACTIVE preset (by camelCase name, numbers only, clamped).
            Dim dials As JsonElement = Nothing
            If root.TryGetProperty("settings", dials) AndAlso dials.ValueKind = JsonValueKind.Object Then
                Dim target = cfg.ActiveSettings()
                For Each prop In dials.EnumerateObject()
                    If prop.Value.ValueKind <> JsonValueKind.Number Then Continue For
                    Dim pi = GetType(BroadcastSoundSettings).GetProperty(prop.Name,
                        Reflection.BindingFlags.Public Or Reflection.BindingFlags.Instance Or Reflection.BindingFlags.IgnoreCase)
                    If pi Is Nothing OrElse Not pi.CanWrite Then Continue For
                    Dim v = prop.Value.GetDouble()
                    If pi.PropertyType Is GetType(Integer) Then
                        pi.SetValue(target, CInt(Math.Round(v)))
                    ElseIf pi.PropertyType Is GetType(Double) Then
                        pi.SetValue(target, v)
                    Else
                        Continue For
                    End If
                    changes.Add($"{pi.Name}={v}")
                Next
                target.Clamp()
            End If

            Dim saveAs = JsonStr(root, "savePresetAs")
            If saveAs IsNot Nothing Then
                saveAs = saveAs.Trim()
                If saveAs.Length = 0 OrElse saveAs.Length > 60 Then Return "invalidPresetName"
                Dim preset As New BroadcastSoundPreset With {
                    .Id = "p" & DateTime.UtcNow.Ticks.ToString("x"),
                    .Name = saveAs,
                    .Settings = cfg.ActiveSettings().Clone()}
                cfg.Presets.Add(preset)
                cfg.ActivePreset = preset.Id
                changes.Add($"saved preset '{saveAs}'")
            End If
            Return Nothing
        End Function

        Private Function BroadcastAdminPayload(svc As AudioBroadcastService) As Object
            Dim cfg = svc.Config
            cfg.EnsureDefaults()
            Dim sources As New List(Of String) From {BroadcastSourceKind.None.ToString()}
            If svc.SoundCardSupported Then sources.Add(BroadcastSourceKind.SoundCard.ToString())
            If svc.LoopbackSupported Then sources.Add(BroadcastSourceKind.ComputerSound.ToString())
            sources.Add(BroadcastSourceKind.WebMic.ToString())
            sources.Add(BroadcastSourceKind.TestTone.ToString())
            Return New With {
                .source = cfg.Source.ToString(),
                .deviceName = If(cfg.DeviceName, ""),
                .name = If(cfg.Name, ""),
                .activePreset = cfg.ActivePreset,
                .presets = cfg.Presets.Select(Function(p) New With {
                    .id = p.Id, .name = If(p.Name, ""), .builtIn = p.IsBuiltIn, .settings = p.Settings}).ToList(),
                .ranges = BroadcastSoundSettings.Ranges,
                .outputRates = BroadcastSoundSettings.OutputRates,
                .sources = sources,
                .devices = If(svc.SoundCardSupported, svc.SoundCardDevices(), New List(Of String)()),
                .available = svc.Available,
                .listeners = svc.ListenerCount,
                .receiving = svc.Receiving,
                .captureError = svc.CaptureError,
                .webMicConnected = svc.WebMicConnected}
        End Function

        ''' <summary>Reads a socket until it closes. onBinary gets each complete binary
        ''' message (Nothing = discard everything); onText each complete text message.</summary>
        Private Async Function ReceiveUntilCloseAsync(ws As WebSocket, onBinary As Action(Of Byte(), Integer),
                                                      ct As CancellationToken,
                                                      Optional onText As Action(Of String) = Nothing) As Task
            Dim buf(65535) As Byte
            Dim filled = 0
            While ws.State = WebSocketState.Open AndAlso Not ct.IsCancellationRequested
                Dim r = Await ws.ReceiveAsync(New ArraySegment(Of Byte)(buf, filled, buf.Length - filled), ct).ConfigureAwait(False)
                If r.MessageType = WebSocketMessageType.Close Then Exit While
                filled += r.Count
                If r.EndOfMessage OrElse filled = buf.Length Then
                    If r.MessageType = WebSocketMessageType.Binary AndAlso onBinary IsNot Nothing Then onBinary(buf, filled)
                    If r.MessageType = WebSocketMessageType.Text AndAlso onText IsNot Nothing AndAlso r.EndOfMessage Then
                        onText(System.Text.Encoding.UTF8.GetString(buf, 0, filled))
                    End If
                    filled = 0
                End If
            End While
        End Function

        ''' <summary>Awaits a socket task; a closed or aborted socket is the normal end.</summary>
        Private Async Function ObserveAsync(t As Task, what As String) As Task
            Try
                Await t.ConfigureAwait(False)
            Catch ex As OperationCanceledException
                ' Normal end (listener left / server stopping).
            Catch ex As WebSocketException
                AppLogger.Log(LogEvents.BCAST_LISTENER_LEAVE, $"Audio broadcast: {what} ended: {ex.Message}")
            End Try
        End Function

        Private Async Function CloseQuietlyAsync(ws As WebSocket) As Task
            If ws.State <> WebSocketState.Open AndAlso ws.State <> WebSocketState.CloseReceived Then Return
            Try
                Using cts As New CancellationTokenSource(TimeSpan.FromSeconds(2))
                    Await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token).ConfigureAwait(False)
                End Using
            Catch ex As Exception When TypeOf ex Is WebSocketException OrElse TypeOf ex Is OperationCanceledException
                AppLogger.Log(LogEvents.BCAST_LISTENER_LEAVE, $"Audio broadcast: socket close not acknowledged: {ex.Message}")
            End Try
        End Function

    End Module

    ''' <summary>IBroadcastListenerSink over a WebSocket (one send at a time).</summary>
    Friend Class WebSocketBroadcastSink
        Implements IBroadcastListenerSink

        Private ReadOnly _ws As WebSocket
        Private ReadOnly _sendLock As New SemaphoreSlim(1, 1)

        Public Sub New(ws As WebSocket)
            _ws = ws
        End Sub

        Public Function SendBinaryAsync(data As Byte(), ct As CancellationToken) As Task Implements IBroadcastListenerSink.SendBinaryAsync
            Return SendAsync(data, WebSocketMessageType.Binary, ct)
        End Function

        Public Function SendTextAsync(text As String, ct As CancellationToken) As Task Implements IBroadcastListenerSink.SendTextAsync
            Return SendAsync(System.Text.Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, ct)
        End Function

        Private Async Function SendAsync(data As Byte(), type As WebSocketMessageType, ct As CancellationToken) As Task
            Await _sendLock.WaitAsync(ct).ConfigureAwait(False)
            Try
                If _ws.State <> WebSocketState.Open Then Throw New OperationCanceledException()
                Await _ws.SendAsync(New ArraySegment(Of Byte)(data), type, True, ct).ConfigureAwait(False)
            Finally
                _sendLock.Release()
            End Try
        End Function
    End Class

End Namespace
