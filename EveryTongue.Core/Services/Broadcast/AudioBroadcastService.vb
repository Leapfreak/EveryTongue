Imports System.Collections.Concurrent
Imports System.Net
Imports System.Net.NetworkInformation
Imports System.Text.Json
Imports System.Threading
Imports System.Threading.Channels
Imports EveryTongue.Models
Imports EveryTongue.Server
Imports EveryTongue.Services.Infrastructure

Namespace Services.Broadcast

    ''' <summary>Where a listener's frames go (a WebSocket in the server; a fake in tests).</summary>
    Public Interface IBroadcastListenerSink
        Function SendBinaryAsync(data As Byte(), ct As CancellationToken) As Task
        Function SendTextAsync(text As String, ct As CancellationToken) As Task
    End Interface

    ''' <summary>
    ''' The audio broadcast for listeners (AUDIO_BROADCAST_PLAN.md). One broadcast,
    ''' always live while a source is chosen, NOT linked to rooms: no STT, no
    ''' translation, no shared timing or code path with rooms.
    '''   capture (sound card / web mic / test tone, mono 48 kHz)
    '''   → SoundChain (once)  → fan-out: one bounded queue per listener (drop-oldest)
    '''   → WS /ws/listen (own socket, never the subtitle socket).
    ''' A sound card or test tone is captured only while someone listens or the admin
    ''' page shows the meters (no idle device use). A slow listener only loses its own
    ''' oldest frames; the capture thread never waits for a socket.
    ''' Wire format: binary = uint32 sequence (little-endian) + PCM16 mono samples of
    ''' one 10 ms frame; text = JSON {type: hello | format | state | replaced}.
    ''' </summary>
    Public Class AudioBroadcastService
        Implements IDisposable

        ''' <summary>Frames a listener may fall behind before its oldest are dropped (300 ms).</summary>
        Public Const ListenerQueueFrames As Integer = 30

        Private ReadOnly _options As ServerOptions
        Private ReadOnly _fallbackConfig As New AudioBroadcastConfig()
        Private ReadOnly _listeners As New ConcurrentDictionary(Of Integer, BroadcastListener)
        Private _nextListenerId As Integer
        Private ReadOnly _lock As New Object()
        Private _chain As SoundChain
        Private _capture As IBroadcastCaptureSource
        Private _captureKind As BroadcastSourceKind = BroadcastSourceKind.None
        Private _captureDevice As String = ""
        Private _captureError As String = ""
        Private _nextCaptureAttempt As DateTime = DateTime.MinValue
        Private _monitorUntil As DateTime = DateTime.MinValue
        Private _noDemandSince As DateTime = DateTime.MinValue
        Private ReadOnly _pending(SoundChain.BlockSamples - 1) As Single
        Private _pendingCount As Integer
        Private _seq As UInteger
        Private _lastFrameUtc As DateTime = DateTime.MinValue
        ' 10 s diagnostic summary (own counters: ReadMeters() belongs to the admin page).
        Private _statFrames As Integer
        Private _statInPeak As Single
        Private _statOutPeak As Integer
        Private _statGateClosedFrames As Integer
        Private _statSince As DateTime = DateTime.UtcNow
        Private ReadOnly _timer As Timer
        Private _webMicSender As IBroadcastListenerSink
        Private _webMicRemote As IPAddress
        ''' <summary>When each address was last logged as refused (log rate limit).</summary>
        Private ReadOnly _refusalLogged As New ConcurrentDictionary(Of String, DateTime)
        Private _disposed As Boolean

        Public Sub New(options As ServerOptions)
            _options = options
            _chain = New SoundChain(Config.ActiveSettings())
            AddHandler _chain.FeedbackGuardFired, AddressOf OnFeedbackGuard
            _timer = New Timer(Sub(state) Tick(), Nothing, 500, 500)
        End Sub

        ''' <summary>The live broadcast config (the head's AppConfig.AudioBroadcast).</summary>
        Public ReadOnly Property Config As AudioBroadcastConfig
            Get
                Dim c = _options?.AudioBroadcastProvider?.Invoke()
                Return If(c, _fallbackConfig)
            End Get
        End Property

        ''' <summary>True when the server can capture from a sound card (Windows head).</summary>
        Public ReadOnly Property SoundCardSupported As Boolean
            Get
                Return _options?.BroadcastCaptureFactory IsNot Nothing
            End Get
        End Property

        ''' <summary>True when the server can capture its own sound output (Windows head).</summary>
        Public ReadOnly Property LoopbackSupported As Boolean
            Get
                Return _options?.BroadcastLoopbackFactory IsNot Nothing
            End Get
        End Property

        ''' <summary>A source is chosen and usable on this server: phones get a Listen entry.</summary>
        Public ReadOnly Property Available As Boolean
            Get
                Dim src = Config.Source
                If src = BroadcastSourceKind.SoundCard Then Return SoundCardSupported
                If src = BroadcastSourceKind.ComputerSound Then Return LoopbackSupported
                Return src <> BroadcastSourceKind.None
            End Get
        End Property

        Public ReadOnly Property ListenerCount As Integer
            Get
                Return _listeners.Count
            End Get
        End Property

        ''' <summary>Sound reached the chain in the last second.</summary>
        Public ReadOnly Property Receiving As Boolean
            Get
                Return (DateTime.UtcNow - _lastFrameUtc).TotalSeconds < 1
            End Get
        End Property

        Public ReadOnly Property CaptureError As String
            Get
                Return _captureError
            End Get
        End Property

        Public ReadOnly Property WebMicConnected As Boolean
            Get
                Return _webMicSender IsNot Nothing
            End Get
        End Property

        Public ReadOnly Property OutputRate As Integer
            Get
                Return _chain.OutputRate
            End Get
        End Property

        ''' <summary>Sound-card inputs (names) from the head; empty when not supported.</summary>
        Public Function SoundCardDevices() As List(Of String)
            Try
                Return If(_options?.BroadcastInputDeviceProvider?.Invoke(), New List(Of String)())
            Catch ex As Exception
                AppLogger.Log(LogEvents.BCAST_DEVICE_ERROR, $"Audio broadcast: listing sound-card inputs failed: {ex.Message}")
                Return New List(Of String)()
            End Try
        End Function

        ''' <summary>Meters for the admin page. Keeps capture running for 3 s (monitoring).</summary>
        Public Function ReadMetersAndMonitor() As BroadcastMeters
            _monitorUntil = DateTime.UtcNow.AddSeconds(3)
            Tick()
            Return _chain.ReadMeters()
        End Function

        ''' <summary>Call after the config changed (admin page, raw editor): applies the
        ''' active preset live, restarts capture when the source changed, tells phones.</summary>
        Public Sub ApplyConfig()
            Dim cfg = Config
            cfg.EnsureDefaults()
            Dim oldRate = _chain.OutputRate
            _chain.Apply(cfg.ActiveSettings())
            SyncLock _lock
                ' Only a new source or device restarts capture (a dial move must not
                ' glitch the sound); Tick() starts the new one when someone listens.
                If _captureKind <> cfg.Source OrElse
                   Not String.Equals(_captureDevice, If(cfg.DeviceName, ""), StringComparison.OrdinalIgnoreCase) Then
                    StopCaptureLocked()
                    _captureError = ""
                    _nextCaptureAttempt = DateTime.MinValue
                End If
            End SyncLock
            Dim msg = If(oldRate <> _chain.OutputRate, "format", "state")
            BroadcastText(HelloJson(msg))
            RefuseLoopingListeners()
            Tick()
        End Sub

        ' ── Listeners ─────────────────────────────────────────────────────────

        ''' <summary>Runs one listener until the sink fails or ct is cancelled. The caller
        ''' reads the socket (to notice the close) and cancels ct. allowSameDevice (admin
        ''' PIN checked by the caller) skips the feedback-loop block: headphones, or tests.</summary>
        Public Async Function RunListenerAsync(sink As IBroadcastListenerSink, remote As String, ct As CancellationToken,
                                               Optional allowSameDevice As Boolean = False) As Task
            Dim id = Interlocked.Increment(_nextListenerId)
            Dim listener As New BroadcastListener(id, sink, If(allowSameDevice, Nothing, ParseIp(remote)))
            Dim loopReason = LoopReasonFor(listener.Remote)
            If loopReason IsNot Nothing Then
                ' Playing here would feed the broadcast back into its own source (a squeal).
                ' Once per address per minute: an old page may keep retrying.
                Dim now = DateTime.UtcNow
                Dim lastLogged As DateTime
                Dim key = If(remote, "?")
                If Not _refusalLogged.TryGetValue(key, lastLogged) OrElse (now - lastLogged).TotalSeconds >= 60 Then
                    _refusalLogged(key) = now
                    AppLogger.Log(LogEvents.BCAST_LOOP_BLOCKED, $"Audio broadcast: listener from {remote} refused — {loopReason} (repeats from this address are logged once a minute)")
                End If
                listener.Enqueue(Text.Encoding.UTF8.GetBytes(RefusedJson()), isText:=True)
                listener.Complete()
                Await listener.PumpAsync(ct).ConfigureAwait(False)
                Return
            End If
            _listeners(id) = listener
            AppLogger.Log(LogEvents.BCAST_LISTENER_JOIN, $"Audio broadcast: listener {id} joined from {remote} ({_listeners.Count} listening)")
            Tick()
            Try
                listener.Enqueue(Text.Encoding.UTF8.GetBytes(HelloJson("hello")), isText:=True)
                Await listener.PumpAsync(ct).ConfigureAwait(False)
            Finally
                Dim removed As BroadcastListener = Nothing
                _listeners.TryRemove(id, removed)
                listener.Complete()
                AppLogger.Log(LogEvents.BCAST_LISTENER_LEAVE,
                    $"Audio broadcast: listener {id} left after {listener.Elapsed.TotalMinutes:0.0} min, {listener.FramesSent} frame(s) sent, {listener.TotalDrops} frame(s) dropped ({_listeners.Count} listening)")
            End Try
        End Function

        Private Function HelloJson(type As String) As String
            Dim cfg = Config
            Dim s = cfg.ActiveSettings()
            Return JsonSerializer.Serialize(New With {
                .type = type,
                .available = Available,
                .name = If(cfg.Name, ""),
                .sampleRate = _chain.OutputRate,
                .jitterMinMs = s.JitterMinMs,
                .jitterMaxMs = s.JitterMaxMs})
        End Function

        ''' <summary>A text message from a listener. Only {"type":"ping","t":n}: answered with
        ''' a pong THROUGH the listener's audio queue, so the phone's round trip includes any
        ''' server-side backlog (the delay measurement). Queued = backlog when the ping arrived.</summary>
        Public Sub HandleListenerText(sink As IBroadcastListenerSink, message As String)
            If message Is Nothing OrElse message.Length > 200 Then Return
            Dim listener = _listeners.Values.FirstOrDefault(Function(l) l.Sink Is sink)
            If listener Is Nothing Then Return
            Try
                Using doc = JsonDocument.Parse(message)
                    Dim root = doc.RootElement
                    Dim typeEl As JsonElement, tEl As JsonElement
                    If root.ValueKind <> JsonValueKind.Object OrElse
                       Not root.TryGetProperty("type", typeEl) OrElse typeEl.GetString() <> "ping" OrElse
                       Not root.TryGetProperty("t", tEl) OrElse tEl.ValueKind <> JsonValueKind.Number Then Return
                    Dim pong = JsonSerializer.Serialize(New With {.type = "pong", .t = tEl.GetDouble(), .queued = listener.Queued})
                    listener.Enqueue(Text.Encoding.UTF8.GetBytes(pong), isText:=True)
                End Using
            Catch ex As JsonException
                AppLogger.Log(LogEvents.BCAST_CLIENT_REPORT, $"Audio broadcast: listener {listener.Id} sent a message that is not JSON (ignored): {ex.Message}")
            End Try
        End Sub

        Private Shared Function RefusedJson() As String
            Return "{""type"":""refused"",""reason"":""sameDevice""}"
        End Function

        Private Shared Function ParseIp(remote As String) As IPAddress
            Dim ip As IPAddress = Nothing
            If Not IPAddress.TryParse(If(remote, ""), ip) Then Return Nothing
            Return If(ip.IsIPv4MappedToIPv6, ip.MapToIPv4(), ip)
        End Function

        ''' <summary>Why a listener at this address would feed the broadcast back into its
        ''' own source, or Nothing when it is safe: the server computer while the source
        ''' is its sound card or its own output; the sending device while it is the web mic.</summary>
        Private Function LoopReasonFor(remote As IPAddress) As String
            If remote Is Nothing Then Return Nothing
            Dim src = Config.Source
            Select Case src
                Case BroadcastSourceKind.SoundCard, BroadcastSourceKind.ComputerSound
                    If IsThisComputer(remote) Then Return $"{remote} is the server computer and the source is {src}"
                Case BroadcastSourceKind.WebMic
                    Dim mic = _webMicRemote
                    If mic IsNot Nothing AndAlso (mic.Equals(remote) OrElse (IsThisComputer(mic) AndAlso IsThisComputer(remote))) Then
                        Return $"{remote} is the device sending the web microphone"
                    End If
            End Select
            Return Nothing
        End Function

        Private Shared Function IsThisComputer(ip As IPAddress) As Boolean
            If IPAddress.IsLoopback(ip) Then Return True
            Try
                For Each nic In NetworkInterface.GetAllNetworkInterfaces()
                    For Each ua In nic.GetIPProperties().UnicastAddresses
                        If ua.Address.Equals(ip) Then Return True
                    Next
                Next
            Catch ex As NetworkInformationException
                AppLogger.Log(LogEvents.BCAST_DEVICE_ERROR, $"Audio broadcast: listing this computer's addresses failed: {ex.Message}")
            End Try
            Return False
        End Function

        ''' <summary>After a source change: stop listeners that would now loop.</summary>
        Private Sub RefuseLoopingListeners()
            For Each l In _listeners.Values
                Dim reason = LoopReasonFor(l.Remote)
                If reason Is Nothing Then Continue For
                Dim removed As BroadcastListener = Nothing
                If Not _listeners.TryRemove(l.Id, removed) Then Continue For
                AppLogger.Log(LogEvents.BCAST_LOOP_BLOCKED, $"Audio broadcast: listener {l.Id} stopped — {reason}")
                l.Enqueue(Text.Encoding.UTF8.GetBytes(RefusedJson()), isText:=True)
                l.Complete()
            Next
        End Sub

        Private Sub BroadcastText(json As String)
            Dim bytes = Text.Encoding.UTF8.GetBytes(json)
            For Each l In _listeners.Values
                l.Enqueue(bytes, isText:=True)
            Next
        End Sub

        ' ── Web-mic source ────────────────────────────────────────────────────

        ''' <summary>A browser starts sending its microphone. The newest sender wins; the
        ''' previous one is told it was replaced.</summary>
        Public Sub AttachWebMicSender(sender As IBroadcastListenerSink, Optional remote As String = Nothing)
            _webMicRemote = ParseIp(remote)
            Dim previous = Interlocked.Exchange(_webMicSender, sender)
            If previous IsNot Nothing AndAlso previous IsNot sender Then
                previous.SendTextAsync("{""type"":""replaced""}", CancellationToken.None).ContinueWith(
                    Sub(t)
                        If t.IsFaulted Then AppLogger.Log(LogEvents.BCAST_SOURCE_CHANGED,
                            $"Audio broadcast: could not tell the previous web microphone it was replaced: {t.Exception?.GetBaseException().Message}")
                    End Sub)
            End If
            AppLogger.Log(LogEvents.BCAST_SOURCE_CHANGED, $"Audio broadcast: web microphone connected from {If(remote, "?")}")
            RefuseLoopingListeners()
        End Sub

        Public Sub DetachWebMicSender(sender As IBroadcastListenerSink)
            If Interlocked.CompareExchange(_webMicSender, Nothing, sender) Is sender Then
                AppLogger.Log(LogEvents.BCAST_SOURCE_CHANGED, "Audio broadcast: web microphone disconnected")
            End If
        End Sub

        ''' <summary>PCM16 mono 48 kHz bytes from the web-mic sender. Ignored unless the
        ''' source is WebMic and this is the current sender.</summary>
        Public Sub PushWebMicPcm(sender As IBroadcastListenerSink, data As Byte(), count As Integer)
            If Config.Source <> BroadcastSourceKind.WebMic OrElse sender IsNot _webMicSender Then Return
            Dim samples = count \ 2
            Dim buf(samples - 1) As Single
            For i = 0 To samples - 1
                buf(i) = BitConverter.ToInt16(data, i * 2) / 32768.0F
            Next
            OnSamples(buf, samples)
        End Sub

        ' ── Capture + processing ──────────────────────────────────────────────

        Private Sub OnSamples(samples As Single(), count As Integer)
            SyncLock _pending
                Dim i = 0
                While i < count
                    Dim take = Math.Min(count - i, SoundChain.BlockSamples - _pendingCount)
                    Array.Copy(samples, i, _pending, _pendingCount, take)
                    _pendingCount += take
                    i += take
                    If _pendingCount = SoundChain.BlockSamples Then
                        ProcessBlock()
                        _pendingCount = 0
                    End If
                End While
            End SyncLock
        End Sub

        Private Sub ProcessBlock()
            For i = 0 To SoundChain.BlockSamples - 1
                Dim a = Math.Abs(_pending(i))
                If a > _statInPeak Then _statInPeak = a
            Next
            Dim pcm = _chain.Process(_pending, SoundChain.BlockSamples)
            _lastFrameUtc = DateTime.UtcNow
            _statFrames += 1
            If Not _chain.GateIsOpen Then _statGateClosedFrames += 1
            For Each v In pcm
                Dim a = Math.Abs(CInt(v))
                If a > _statOutPeak Then _statOutPeak = a
            Next
            If _listeners.IsEmpty OrElse pcm.Length = 0 Then Return
            _seq += 1UI
            Dim frame(4 + pcm.Length * 2 - 1) As Byte
            Buffer.BlockCopy(BitConverter.GetBytes(_seq), 0, frame, 0, 4)
            Buffer.BlockCopy(pcm, 0, frame, 4, pcm.Length * 2)
            For Each l In _listeners.Values
                l.Enqueue(frame, isText:=False)
            Next
        End Sub

        Private Sub OnFeedbackGuard(sender As Object, hz As Double)
            AppLogger.Log(LogEvents.BCAST_FEEDBACK_GUARD,
                $"Audio broadcast: feedback guard muted the broadcast for 3 s (growing tone at {hz:0} Hz) — a phone speaker is probably near a microphone")
        End Sub

        ''' <summary>Starts/stops pull capture (sound card, test tone) on demand. Runs
        ''' every 500 ms and after every listener/admin change.</summary>
        Private Sub Tick()
            If _disposed Then Return
            Try
                ' First: drop reports apply to every source (push sources return early below).
                ReportDrops()
                ReportStats()
                Dim cfg = Config
                Dim demand = Not _listeners.IsEmpty OrElse DateTime.UtcNow < _monitorUntil
                Dim pull = cfg.Source = BroadcastSourceKind.SoundCard OrElse cfg.Source = BroadcastSourceKind.TestTone OrElse
                           cfg.Source = BroadcastSourceKind.ComputerSound
                SyncLock _lock
                    If Not pull Then
                        StopCaptureLocked()
                        Return
                    End If
                    If demand Then
                        _noDemandSince = DateTime.MinValue
                        If _capture Is Nothing AndAlso DateTime.UtcNow >= _nextCaptureAttempt Then StartCaptureLocked(cfg)
                    ElseIf _capture IsNot Nothing Then
                        ' 5 s grace: a phone reconnecting after a Wi-Fi blip does not restart the device.
                        If _noDemandSince = DateTime.MinValue Then _noDemandSince = DateTime.UtcNow
                        If (DateTime.UtcNow - _noDemandSince).TotalSeconds >= 5 Then StopCaptureLocked()
                    End If
                End SyncLock
            Catch ex As Exception
                AppLogger.Log(LogEvents.BCAST_DEVICE_ERROR, $"Audio broadcast: capture control failed: {ex.Message}")
            End Try
        End Sub

        Private Sub StartCaptureLocked(cfg As AudioBroadcastConfig)
            Dim src As IBroadcastCaptureSource = Nothing
            Dim label As String
            Try
                If cfg.Source = BroadcastSourceKind.TestTone Then
                    src = New TestToneSource()
                    label = "test tone"
                ElseIf cfg.Source = BroadcastSourceKind.ComputerSound Then
                    label = "this computer's sound output"
                    If _options?.BroadcastLoopbackFactory Is Nothing Then Return
                    src = _options.BroadcastLoopbackFactory.Invoke()
                Else
                    label = $"sound card '{cfg.DeviceName}'"
                    If _options?.BroadcastCaptureFactory Is Nothing Then Return
                    src = _options.BroadcastCaptureFactory(If(cfg.DeviceName, ""))
                End If
                If src Is Nothing Then
                    Throw New InvalidOperationException("input not found")
                End If
                Dim started = src
                ' Off the capture thread: Stop() may be joining that thread while holding _lock.
                AddHandler started.Failed, Sub(s, reason) Task.Run(Sub() OnCaptureFailed(started, reason))
                started.Start(AddressOf OnSamples)
                _capture = started
                _captureKind = cfg.Source
                _captureDevice = If(cfg.DeviceName, "")
                _captureError = ""
                AppLogger.Log(LogEvents.BCAST_CAPTURE_START, $"Audio broadcast: capture started ({label})")
            Catch ex As Exception
                Try : src?.Dispose() : Catch : End Try
                _captureError = ex.Message
                _nextCaptureAttempt = DateTime.UtcNow.AddSeconds(5)
                AppLogger.Log(LogEvents.BCAST_DEVICE_ERROR, $"Audio broadcast: capture could not start ({cfg.Source} '{cfg.DeviceName}'): {ex.Message} — retrying every 5 s while someone listens")
            End Try
        End Sub

        Private Sub OnCaptureFailed(src As IBroadcastCaptureSource, reason As String)
            SyncLock _lock
                If _capture IsNot src Then Return
                _capture = Nothing
                _captureError = reason
                _nextCaptureAttempt = DateTime.UtcNow.AddSeconds(5)
            End SyncLock
            Try : src.Dispose() : Catch ex As Exception
                AppLogger.Log(LogEvents.BCAST_DEVICE_ERROR, $"Audio broadcast: closing the failed capture: {ex.Message}")
            End Try
            AppLogger.Log(LogEvents.BCAST_DEVICE_ERROR, $"Audio broadcast: capture stopped by itself: {reason} — retrying every 5 s while someone listens")
        End Sub

        Private Sub StopCaptureLocked()
            Dim c = _capture
            _capture = Nothing
            _captureKind = BroadcastSourceKind.None
            _captureDevice = ""
            If c Is Nothing Then Return
            Try
                c.Stop()
                c.Dispose()
            Catch ex As Exception
                AppLogger.Log(LogEvents.BCAST_DEVICE_ERROR, $"Audio broadcast: stopping capture failed: {ex.Message}")
            End Try
            AppLogger.Log(LogEvents.BCAST_CAPTURE_STOP, "Audio broadcast: capture stopped (nobody listening, or the source changed)")
        End Sub

        ''' <summary>Every 10 s while someone listens: what the chain processed and sent.</summary>
        Private Sub ReportStats()
            If (DateTime.UtcNow - _statSince).TotalSeconds < 10 Then Return
            Dim frames, gateClosed, outPeak As Integer
            Dim inPeak As Single
            SyncLock _pending
                frames = _statFrames : gateClosed = _statGateClosedFrames
                inPeak = _statInPeak : outPeak = _statOutPeak
                _statFrames = 0 : _statGateClosedFrames = 0 : _statInPeak = 0 : _statOutPeak = 0
            End SyncLock
            Dim secs = (DateTime.UtcNow - _statSince).TotalSeconds
            _statSince = DateTime.UtcNow
            If _listeners.IsEmpty Then Return
            AppLogger.Log(LogEvents.BCAST_STATS,
                $"Audio broadcast: last {secs:0}s source={Config.Source} frames processed={frames} " &
                $"input peak={SoundChain.GainToDb(inPeak):0.0} dBFS output peak={SoundChain.GainToDb(outPeak / 32767.0):0.0} dBFS " &
                $"gate closed={gateClosed}/{frames} frames; {_listeners.Count} listening")
        End Sub

        ''' <summary>Rate-limited drop report: one line per listener per 10 s at most.</summary>
        Private Sub ReportDrops()
            For Each l In _listeners.Values
                Dim n = l.TakeDropsToReport(TimeSpan.FromSeconds(10))
                If n > 0 Then
                    AppLogger.Log(LogEvents.BCAST_LISTENER_DROPS,
                        $"Audio broadcast: listener {l.Id} fell behind — {n} frame(s) dropped (weak Wi-Fi or a busy phone)")
                End If
            Next
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            _disposed = True
            _timer.Dispose()
            SyncLock _lock
                StopCaptureLocked()
            End SyncLock
        End Sub
    End Class

    ''' <summary>One listener: a bounded drop-oldest queue and the loop that empties it
    ''' into the sink. Enqueue never blocks the capture thread.</summary>
    Friend Class BroadcastListener
        Private ReadOnly _sink As IBroadcastListenerSink
        Private ReadOnly _queue As Channel(Of (Data As Byte(), IsText As Boolean))
        Private ReadOnly _started As DateTime = DateTime.UtcNow
        Private _drops As Integer
        Private _reportedDrops As Integer
        Private _lastReport As DateTime = DateTime.UtcNow

        Public ReadOnly Property Id As Integer

        ''' <summary>The listener's address (Nothing in tests), for the feedback-loop block.</summary>
        Public ReadOnly Property Remote As IPAddress

        Public Sub New(id As Integer, sink As IBroadcastListenerSink, remote As IPAddress)
            Me.Id = id
            Me.Remote = remote
            _sink = sink
            _queue = Channel.CreateBounded(Of (Data As Byte(), IsText As Boolean))(
                New BoundedChannelOptions(AudioBroadcastService.ListenerQueueFrames) With {
                    .FullMode = BoundedChannelFullMode.DropOldest,
                    .SingleReader = True,
                    .SingleWriter = False},
                Sub(dropped) Interlocked.Increment(_drops))
        End Sub

        Public ReadOnly Property Elapsed As TimeSpan
            Get
                Return DateTime.UtcNow - _started
            End Get
        End Property

        Private _framesSent As Integer

        ''' <summary>Audio frames written to the socket.</summary>
        Public ReadOnly Property FramesSent As Integer
            Get
                Return _framesSent
            End Get
        End Property

        Public ReadOnly Property TotalDrops As Integer
            Get
                Return _drops
            End Get
        End Property

        Public Sub Enqueue(data As Byte(), isText As Boolean)
            _queue.Writer.TryWrite((data, isText))
        End Sub

        Public ReadOnly Property Sink As IBroadcastListenerSink
            Get
                Return _sink
            End Get
        End Property

        ''' <summary>Items waiting to be sent (each audio item = 10 ms of backlog).</summary>
        Public ReadOnly Property Queued As Integer
            Get
                Return _queue.Reader.Count
            End Get
        End Property

        Public Sub Complete()
            _queue.Writer.TryComplete()
        End Sub

        Public Function TakeDropsToReport(interval As TimeSpan) As Integer
            If DateTime.UtcNow - _lastReport < interval Then Return 0
            _lastReport = DateTime.UtcNow
            Dim total = _drops
            Dim n = total - _reportedDrops
            _reportedDrops = total
            Return n
        End Function

        Public Async Function PumpAsync(ct As CancellationToken) As Task
            Try
                While Await _queue.Reader.WaitToReadAsync(ct).ConfigureAwait(False)
                    Dim item As (Data As Byte(), IsText As Boolean) = Nothing
                    While _queue.Reader.TryRead(item)
                        If item.IsText Then
                            Await _sink.SendTextAsync(Text.Encoding.UTF8.GetString(item.Data), ct).ConfigureAwait(False)
                        Else
                            Await _sink.SendBinaryAsync(item.Data, ct).ConfigureAwait(False)
                            Interlocked.Increment(_framesSent)
                        End If
                    End While
                End While
            Catch ex As OperationCanceledException
                ' Listener closed — normal end.
            End Try
        End Function
    End Class

End Namespace
