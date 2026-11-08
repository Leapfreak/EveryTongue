Imports System.Collections.Concurrent
Imports System.Threading
Imports Microsoft.Extensions.Logging
Imports EveryTongue.Services.Infrastructure
Imports EveryTongue.Services.Interfaces

Namespace Services.Rooms
    ''' <summary>
    ''' Tracks per-room engine readiness and relays it to web room clients so people
    ''' don't speak before STT is capturing (lost first words) and can see when the
    ''' translation model has finished warming. Messages are TRANSIENT: the client shows
    ''' them while loading and removes them once ready (no persistent clutter).
    '''
    ''' Wire protocol (room-scoped WebSocket text frame):
    '''   {"type":"roomStatus","scope":"stt"|"translation","state":"preparing"|"ready"}
    '''   {"type":"roomStatus","scope":"stt","state":"failed","detail":"<engine's reason>"}
    '''   {"type":"roomStatus","scope":"input","state":"silent"|"ok"}   (capture input signal, see SetInputSignal)
    '''
    ''' When the caller supplies an STT STATE probe (the engine says starting / ready /
    ''' failed), the STT wait has no timer and no fail-open: it ends on the engine's own
    ''' answer, and a failure is sent as "failed" with the reason instead of a false
    ''' "ready". The legacy yes/no probes below keep their fail-open timeout.
    '''
    ''' STT readiness gates the mic/PTT on the client; translation readiness is a
    ''' non-blocking note (you can speak before it loads — the translation just appears
    ''' once it's ready). Cloud/inline translation engines are treated ready immediately
    ''' (no note). The poll loops are fail-open: on timeout they broadcast "ready" so a
    ''' dropped message can never permanently trap a client's mic.
    ''' </summary>
    Public Class RoomReadinessNotifier
        Private ReadOnly _subtitle As ISubtitleService
        Private ReadOnly _logger As ILogger(Of RoomReadinessNotifier)
        Private ReadOnly _states As New ConcurrentDictionary(Of String, RoomState)()

        Private Class RoomState
            Public Watching As Boolean
            Public SttReady As Boolean
            Public TranslationApplies As Boolean
            Public TranslationReady As Boolean
            Public SttFailed As Boolean
            Public SttFailDetail As String = ""
            ''' <summary>The capture input has no signal (the host is told until it returns).</summary>
            Public InputSilent As Boolean
            ''' <summary>Which watch owns this state. A replacing watch (engine restart)
            ''' increments it; an older watch still finishing must not broadcast or
            ''' change state (it would report the stopped engine as "failed").</summary>
            Public Generation As Integer
        End Class

        Public Sub New(subtitle As ISubtitleService, logger As ILogger(Of RoomReadinessNotifier))
            _subtitle = subtitle
            _logger = logger
        End Sub

        ''' <summary>True when a readiness watch is already running for the room.</summary>
        Public Function IsWatching(roomId As String) As Boolean
            Dim st As RoomState = Nothing
            Return _states.TryGetValue(roomId, st) AndAlso st.Watching
        End Function

        ''' <summary>
        ''' Begin (idempotent) watching a room's readiness. Broadcasts "preparing"
        ''' immediately for STT (and translation when a probe is supplied), polls each
        ''' probe until ready or timeout, then broadcasts the "ready" transition.
        ''' A Nothing translationProbe means translation needs no note (cloud/inline/none).
        ''' </summary>
        Public Sub Watch(roomId As String,
                         sttProbe As Func(Of CancellationToken, Task(Of Boolean)),
                         translationProbe As Func(Of CancellationToken, Task(Of Boolean)),
                         Optional sttAlreadyReady As Boolean = False,
                         Optional timeoutSeconds As Integer = 60,
                         Optional sttProcessAlive As Func(Of Boolean) = Nothing,
                         Optional sttActivityMs As Func(Of Long) = Nothing,
                         Optional onSummary As Action(Of Boolean, Long, Boolean, Long) = Nothing,
                         Optional sttStateProbe As Func(Of CancellationToken, Task(Of Pipeline.EngineStateResult)) = Nothing,
                         Optional replace As Boolean = False,
                         Optional ct As CancellationToken = Nothing)
            If String.IsNullOrEmpty(roomId) OrElse (sttProbe Is Nothing AndAlso sttStateProbe Is Nothing) Then Return
            Dim st = _states.GetOrAdd(roomId, Function(k) New RoomState())
            Dim gen As Integer
            Dim wasSilent = False
            SyncLock st
                If st.Watching AndAlso Not replace Then
                    ' Already tracked — do NOT re-broadcast to the whole room (that would flash
                    ' the indicator at members who already saw it / are unaffected). A new client
                    ' gets the current state targeted via ResendStateToClient instead.
                    ' replace=True (a NEW engine after a restart) takes the room over instead.
                    Return
                End If
                st.Generation += 1
                gen = st.Generation
                st.Watching = True
                st.SttReady = sttAlreadyReady
                st.SttFailed = False
                st.SttFailDetail = ""
                st.TranslationApplies = (translationProbe IsNot Nothing)
                st.TranslationReady = (translationProbe Is Nothing)
                ' A new engine starts a new capture with a fresh signal watch.
                wasSilent = st.InputSilent
                st.InputSilent = False
            End SyncLock
            If wasSilent Then Send(roomId, "input", "ok")

            ' Only announce engines that are STILL loading. If STT is already ready (e.g. a second
            ' conversation room reusing the already-warm shared live-server) nothing is broadcast,
            ' so unaffected people never see a message.
            BroadcastPreparing(roomId, st)

            ' This watch still owns the room: not replaced, not cancelled, room not closed.
            Dim isCurrent = Function() As Boolean
                                Dim now As RoomState = Nothing
                                Return Not ct.IsCancellationRequested AndAlso
                                       _states.TryGetValue(roomId, now) AndAlso now Is st AndAlso
                                       st.Generation = gen
                            End Function

            Task.Run(Async Function()
                         Dim watchStart = Environment.TickCount64
                         Dim sttOkForSummary = st.SttReady
                         Dim sttMs As Long = 0
                         Dim txOkForSummary = st.TranslationReady
                         Dim txMs As Long = -1   ' -1 = no translation wait applied
                         Try
                             If Not st.SttReady Then
                                 ' Progress-aware when the caller supplies process/activity
                                 ' signals (ENGINE_CONCURRENCY_PLAN): a loading engine keeps
                                 ' its "preparing" state as long as it shows life; fail-open
                                 ' fires only on real silence or process death. Without
                                 ' signals, the legacy fixed-timeout poll applies.
                                 Dim sttOk As Boolean
                                 If sttStateProbe IsNot Nothing Then
                                     ' The engine reports its own state - wait for a definite
                                     ' answer; no idle timer, no fail-open.
                                     Dim r = Await Pipeline.SidecarReadiness.WaitForStateAsync(
                                         $"room={roomId} STT readiness",
                                         sttStateProbe, sttProcessAlive,
                                         ct, pollIntervalMs:=400).ConfigureAwait(False)
                                     ' Replaced by a restart's watch, cancelled, or the room closed:
                                     ' the stopped engine's outcome is not news - say nothing.
                                     If Not isCurrent() Then Return
                                     sttMs = Environment.TickCount64 - watchStart
                                     If r.Outcome = Pipeline.ReadinessOutcome.Ready Then
                                         st.SttReady = True
                                         sttOkForSummary = True
                                         Send(roomId, "stt", "ready")
                                         AppLogger.Log(LogEvents.ROOM_READINESS, $"room={roomId} STT ready")
                                     Else
                                         Dim reason = If(r.Outcome = Pipeline.ReadinessOutcome.ProcessExited,
                                                         "speech engine process stopped",
                                                         If(String.IsNullOrEmpty(r.LastProbeError), r.Outcome.ToString(), r.LastProbeError))
                                         st.SttFailed = True
                                         st.SttFailDetail = reason
                                         sttOkForSummary = False
                                         SendFailed(roomId, reason)
                                         ' A failed start is not final: the host's Reset Pipeline
                                         ' restarts the engine and must be watched (and announced) again.
                                         SyncLock st
                                             st.Watching = False
                                         End SyncLock
                                         AppLogger.Log(LogEvents.ROOM_READINESS_FAILED,
                                             $"room={roomId} STT FAILED to start ({r.Outcome}): {reason} - 'failed' sent to the room")
                                     End If
                                 ElseIf sttProcessAlive IsNot Nothing AndAlso sttActivityMs IsNot Nothing Then
                                     Dim r = Await Pipeline.SidecarReadiness.WaitAsync(
                                         $"room={roomId} STT readiness",
                                         sttProbe, sttProcessAlive, sttActivityMs,
                                         CancellationToken.None, pollIntervalMs:=400).ConfigureAwait(False)
                                     sttOk = (r.Outcome = Pipeline.ReadinessOutcome.Ready)
                                 Else
                                     sttOk = Await PollUntil(sttProbe, timeoutSeconds, 400).ConfigureAwait(False)
                                 End If
                                 If sttStateProbe Is Nothing Then
                                     st.SttReady = True
                                     sttOkForSummary = sttOk
                                     sttMs = Environment.TickCount64 - watchStart
                                     Send(roomId, "stt", "ready")
                                     If sttOk Then
                                         AppLogger.Log(LogEvents.ROOM_READINESS, $"room={roomId} STT ready")
                                     Else
                                         AppLogger.Log(LogEvents.ROOM_READINESS_TIMEOUT,
                                             $"room={roomId} STT readiness gave up (no progress or engine died) — 'ready' sent fail-open, but the engine never reported capturing")
                                     End If
                                 End If
                             End If
                             If Not isCurrent() Then Return
                             If st.TranslationApplies AndAlso Not st.TranslationReady AndAlso translationProbe IsNot Nothing Then
                                 Dim txStart = Environment.TickCount64
                                 Dim txOk = Await PollUntil(translationProbe, timeoutSeconds, 500).ConfigureAwait(False)
                                 st.TranslationReady = True
                                 txOkForSummary = txOk
                                 txMs = Environment.TickCount64 - txStart
                                 Send(roomId, "translation", "ready")
                                 If txOk Then
                                     AppLogger.Log(LogEvents.ROOM_READINESS, $"room={roomId} translation ready")
                                 Else
                                     AppLogger.Log(LogEvents.ROOM_READINESS_TIMEOUT,
                                         $"room={roomId} translation readiness poll timed out after {timeoutSeconds}s — 'ready' sent fail-open, but the backend never reported available")
                                 End If
                             End If
                         Catch
                             ' One-shot readiness push is best-effort — the room UI also polls /status.
                         End Try
                         If Not isCurrent() Then Return
                         Try
                             onSummary?.Invoke(sttOkForSummary, sttMs, txOkForSummary, txMs)
                         Catch
                             ' Summary is log-only — never disturb the readiness push.
                         End Try
                     End Function)
        End Sub

        ''' <summary>Poll the probe every intervalMs until it returns True or the timeout elapses (fail-open).
        ''' Returns True when the probe reported ready, False on timeout — so the caller can log
        ''' the fail-open honestly instead of claiming "ready".</summary>
        Private Shared Async Function PollUntil(probe As Func(Of CancellationToken, Task(Of Boolean)),
                                                timeoutSeconds As Integer, intervalMs As Integer) As Task(Of Boolean)
            Dim startTick = Environment.TickCount64
            Dim limit As Long = CLng(timeoutSeconds) * 1000
            While Environment.TickCount64 - startTick < limit
                Dim ok = False
                Try
                    ok = Await probe(CancellationToken.None).ConfigureAwait(False)
                Catch
                    ' Probe failure = not ready — retried on the next tick.
                    ok = False
                End Try
                If ok Then Return True
                Await Task.Delay(intervalMs).ConfigureAwait(False)
            End While
            ' Timed out — caller treats the engine as ready so the mic is never trapped.
            Return False
        End Function

        ''' <summary>
        ''' Re-send the current readiness state to one (late-joining) client — but ONLY for
        ''' engines that are still loading. A joiner of an already-ready room is told nothing
        ''' (their mic stays enabled by default), so unaffected people never see a message.
        ''' </summary>
        Public Sub ResendStateToClient(roomId As String, clientId As String)
            Dim st As RoomState = Nothing
            If Not _states.TryGetValue(roomId, st) Then Return
            If st.SttFailed Then
                _subtitle.SendRawToClient(clientId, FailedMsg(st.SttFailDetail))
            ElseIf Not st.SttReady Then
                SendTo(clientId, "stt", "preparing")
            End If
            If st.TranslationApplies AndAlso Not st.TranslationReady Then
                SendTo(clientId, "translation", "preparing")
            End If
            If st.InputSilent Then SendTo(clientId, "input", "silent")
        End Sub

        ''' <summary>
        ''' The room's capture input lost (False) or regained (True) its signal. Sent to
        ''' the room as {"type":"roomStatus","scope":"input","state":"silent"|"ok"}; the web
        ''' client shows the host "No signal on audio input" until "ok". Only changes are sent.
        ''' </summary>
        Public Sub SetInputSignal(roomId As String, hasSignal As Boolean)
            If String.IsNullOrEmpty(roomId) Then Return
            ' Normally the room's Watch made the state. If not, the new state must not claim
            ' the engine is loading (a late joiner would get "preparing" and a disabled mic).
            Dim st = _states.GetOrAdd(roomId, Function(k) New RoomState With {.SttReady = True, .TranslationReady = True})
            Dim changed As Boolean
            SyncLock st
                changed = (st.InputSilent = hasSignal)
                st.InputSilent = Not hasSignal
            End SyncLock
            If changed Then Send(roomId, "input", If(hasSignal, "ok", "silent"))
        End Sub

        ''' <summary>Forget a room's readiness state (on room close).</summary>
        Public Sub ClearRoom(roomId As String)
            Dim st As RoomState = Nothing
            _states.TryRemove(roomId, st)
        End Sub

        ''' <summary>Broadcast "preparing" to the room, but only for engines that are still loading.</summary>
        Private Sub BroadcastPreparing(roomId As String, st As RoomState)
            If Not st.SttReady AndAlso Not st.SttFailed Then Send(roomId, "stt", "preparing")
            If st.TranslationApplies AndAlso Not st.TranslationReady Then
                Send(roomId, "translation", "preparing")
            End If
        End Sub

        Private Sub Send(roomId As String, scope As String, state As String)
            _subtitle.BroadcastRawToRoom(roomId, Msg(scope, state), "")
        End Sub

        Private Sub SendTo(clientId As String, scope As String, state As String)
            _subtitle.SendRawToClient(clientId, Msg(scope, state))
        End Sub

        Private Sub SendFailed(roomId As String, detail As String)
            _subtitle.BroadcastRawToRoom(roomId, FailedMsg(detail), "")
        End Sub

        ''' <summary>The STT "failed" frame; the engine's reason is JSON-escaped (it is free text).</summary>
        Private Shared Function FailedMsg(detail As String) As String
            Return Text.Json.JsonSerializer.Serialize(New With {
                .type = "roomStatus", .scope = "stt", .state = "failed", .detail = If(detail, "")})
        End Function

        Private Shared Function Msg(scope As String, state As String) As String
            Return $"{{""type"":""roomStatus"",""scope"":""{scope}"",""state"":""{state}""}}"
        End Function
    End Class
End Namespace
