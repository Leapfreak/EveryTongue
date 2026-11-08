Imports System.Collections.Concurrent
Imports EveryTongue.Services.Infrastructure

Namespace Services.Rooms

    ''' <summary>
    ''' Manages room lifecycle: create, list, join, leave, destroy.
    ''' Thread-safe — called from HTTP endpoints and WebSocket handlers concurrently.
    ''' </summary>
    Public Class RoomManager

        Private ReadOnly _rooms As New ConcurrentDictionary(Of String, Room)()
        Private ReadOnly _idleTimer As System.Timers.Timer
        ' Real socket-liveness probe for ClaimHost. Room membership alone is stale during
        ' a page refresh: the old connection is still listed while the same person reclaims.
        Private ReadOnly _subtitles As Interfaces.ISubtitleService

        ''' <summary>A room closed itself (empty-room idle timeout or the template's
        ''' automatic close). The server wires this to the same broadcast + backend
        ''' stop as a host close.</summary>
        Public Event RoomExpired(roomId As String)

        ''' <summary>True only for the room's current host. An empty id is never the host:
        ''' a room without a host has HostClientId "" (rooms are created hostless), and
        ''' "" = "" must not let an anonymous request pause, kick or close it.</summary>
        Public Shared Function IsHost(room As Room, clientId As String) As Boolean
            Return room IsNot Nothing AndAlso Not String.IsNullOrEmpty(clientId) AndAlso
                   String.Equals(room.HostClientId, clientId, StringComparison.Ordinal)
        End Function

        Public Sub New(Optional subtitles As Interfaces.ISubtitleService = Nothing)
            _subtitles = subtitles
            ' Check for idle rooms every 60 seconds
            _idleTimer = New System.Timers.Timer(60000)
            AddHandler _idleTimer.Elapsed, Sub(s, e) CleanupIdleRooms()
            _idleTimer.AutoReset = True
            _idleTimer.Start()
        End Sub

        ''' <summary>
        ''' Create a new room. Returns the created room.
        ''' </summary>
        Public Function CreateRoom(name As String,
                                    type As RoomType,
                                    visibility As RoomVisibility,
                                    hostClientId As String,
                                    Optional templateId As String = "",
                                    Optional translationBackendKey As String = "") As Room

            Dim room As New Room() With {
                .Id = GenerateRoomId(),
                .Name = If(name, ""),
                .Type = type,
                .Visibility = visibility,
                .HostClientId = hostClientId,
                .HostToken = Guid.NewGuid().ToString("N"),
                .TemplateId = If(templateId, ""),
                .TranslationBackendKey = If(translationBackendKey, "")
            }

            ' Conversation rooms default to private
            If type = RoomType.Conversation AndAlso visibility = RoomVisibility.Public Then
                room.Visibility = RoomVisibility.Private
            End If

            ' Private conversation rooms don't retain transcripts by default
            If type = RoomType.Conversation AndAlso room.Visibility = RoomVisibility.Private Then
                room.Config.RetainTranscript = False
            End If

            _rooms.TryAdd(room.Id, room)
            AppLogger.Log(LogEvents.ROOM_CREATED, $"Created room '{room.Name}' ({room.Type}, {room.Visibility}) id={room.Id}")
            Return room
        End Function

        ''' <summary>
        ''' Get a room by ID. Returns Nothing if not found or inactive.
        ''' </summary>
        Public Function GetRoom(roomId As String) As Room
            If String.IsNullOrEmpty(roomId) Then Return Nothing
            Dim room As Room = Nothing
            If _rooms.TryGetValue(roomId, room) AndAlso room.IsActive Then
                Return room
            End If
            Return Nothing
        End Function

        ''' <summary>
        ''' A room regardless of active state. Closed rooms linger until the
        ''' purge in CleanupIdleRooms (~1h) — that window is what lets the
        ''' post-close feedback endpoint validate the room id and name.
        ''' </summary>
        Public Function GetRoomIncludingClosed(roomId As String) As Room
            If String.IsNullOrEmpty(roomId) Then Return Nothing
            Dim room As Room = Nothing
            _rooms.TryGetValue(roomId, room)
            Return room
        End Function

        ''' <summary>
        ''' List all active public rooms (for the lobby).
        ''' </summary>
        Public Function GetPublicRooms() As List(Of Room)
            Return _rooms.Values.
                Where(Function(r) r.IsActive AndAlso r.Visibility = RoomVisibility.Public).
                OrderByDescending(Function(r) r.CreatedAt).
                ToList()
        End Function

        ''' <summary>
        ''' List all active rooms (for the server dashboard).
        ''' </summary>
        Public Function GetAllRooms() As List(Of Room)
            Return _rooms.Values.
                Where(Function(r) r.IsActive).
                OrderByDescending(Function(r) r.CreatedAt).
                ToList()
        End Function

        ''' <summary>
        ''' Add a client to a room. Returns False if room not found or is locked.
        ''' </summary>
        Public Function JoinRoom(roomId As String, clientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            If room.IsLocked Then
                AppLogger.Log(LogEvents.ROOM_LOCKED, $"Client {clientId} rejected from locked room '{room.Name}'")
                Return False
            End If
            room.ClientIds.TryAdd(clientId, 0)
            room.TouchActivity()

            ' Joining never makes anyone host. Host is claimed only with the creator's
            ' host token or the admin PIN (ClaimHost); a room without a host stays up.
            ' (The old "first joiner becomes host" rule handed a lobby-created
            ' conference to whichever guest scanned the QR before the creator arrived.)

            AppLogger.Log(LogEvents.ROOM_CLIENT_JOINED, $"Client {clientId} joined room '{room.Name}' ({room.ClientCount} clients)")
            Return True
        End Function

        ''' <summary>
        ''' Reclaim host via stored host token or admin PIN. Returns True on success.
        ''' A valid credential always wins (last claimer becomes host) — see comment below.
        ''' </summary>
        Public Function ClaimHost(roomId As String, hostToken As String, newClientId As String,
                                  adminPinValid As Boolean, ByRef previousHostId As String) As Boolean
            previousHostId = ""
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            Dim tokenOk = Not String.IsNullOrEmpty(hostToken) AndAlso room.HostToken = hostToken
            If Not tokenOk AndAlso Not adminPinValid Then Return False
            ' A valid host token (or admin PIN) ALWAYS wins — the token is the room-ownership
            ' credential, held only by the creator's browser. The old "reject while current
            ' host still connected" guard locked owners out for MINUTES after a page refresh:
            ' an abruptly-killed phone connection stays half-open (membership listed, socket
            ' nominally Open) until a send fails, and no timer reaps it. Field evidence
            ' 20260712_103107: reclaim rejections persisted 30s-2min after every refresh.
            ' Cost of accepting: a second tab of the SAME browser could take host over (it has
            ' the same token). The web client therefore claims only from the tab marked as
            ' the host tab (sessionStorage), and the displaced client is told (hostLost) so
            ' it drops its host UI - field 2026-10-05: four tabs on one PC each took host.
            If Not String.IsNullOrEmpty(room.HostClientId) AndAlso
               room.HostClientId <> newClientId AndAlso
               room.ClientIds.ContainsKey(room.HostClientId) AndAlso
               (_subtitles Is Nothing OrElse _subtitles.IsClientConnected(room.HostClientId)) Then
                AppLogger.Log(LogEvents.ROOM_CLIENT_JOINED, $"Host transferred for room '{room.Name}' — previous host {room.HostClientId} appears connected but claimant presented a valid credential")
            End If
            If room.HostClientId <> newClientId Then previousHostId = If(room.HostClientId, "")
            room.HostClientId = newClientId
            room.TouchActivity()
            AppLogger.Log(LogEvents.ROOM_CLIENT_JOINED, $"Host reclaimed for room '{room.Name}' by {newClientId}")
            Return True
        End Function

        ''' <summary>
        ''' Kick a client from a room. Only the host can kick.
        ''' </summary>
        Public Function KickClient(roomId As String, clientId As String, requestingClientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            If Not IsHost(room, requestingClientId) Then Return False
            Dim dummy As Byte
            Dim removed = room.ClientIds.TryRemove(clientId, dummy)
            If removed Then
                room.TouchActivity()
                AppLogger.Log(LogEvents.ROOM_CLIENT_LEFT, $"Client {clientId} kicked from room '{room.Name}' by host {requestingClientId}")
            End If
            Return removed
        End Function

        ''' <summary>
        ''' Lock or unlock a room. Only the host can change lock state.
        ''' </summary>
        Public Function SetLocked(roomId As String, locked As Boolean, requestingClientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            If Not IsHost(room, requestingClientId) Then Return False
            room.IsLocked = locked
            room.TouchActivity()
            AppLogger.Log(LogEvents.ROOM_LOCKED, $"Room '{room.Name}' locked={locked} by host {requestingClientId}")
            Return True
        End Function

        ''' <summary>
        ''' Set PTT mode for a room. Only the host can change.
        ''' </summary>
        Public Function SetPttMode(roomId As String, mode As String, requestingClientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            If Not IsHost(room, requestingClientId) Then Return False
            If mode <> "hold" AndAlso mode <> "toggle" Then Return False
            room.Config.PttMode = mode
            room.TouchActivity()
            AppLogger.Log(LogEvents.ROOM_PAUSED, $"Room '{room.Name}' PTT mode={mode} by host {requestingClientId}")
            Return True
        End Function

        Public Function SetScriptureVocab(roomId As String, enabled As Boolean, requestingClientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            If Not IsHost(room, requestingClientId) Then Return False
            room.Config.ScriptureVocab = enabled
            room.TouchActivity()
            AppLogger.Log(LogEvents.ROOM_PAUSED, $"Room '{room.Name}' scripture vocab={enabled} by host {requestingClientId}")
            Return True
        End Function

        ''' <summary>
        ''' Pause or resume commit broadcasting for a room. Only the host can change.
        ''' </summary>
        Public Function SetPaused(roomId As String, paused As Boolean, requestingClientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            If Not IsHost(room, requestingClientId) Then Return False
            room.Config.IsPaused = paused
            room.TouchActivity()
            AppLogger.Log(LogEvents.ROOM_PAUSED, $"Room '{room.Name}' paused={paused} by host {requestingClientId}")
            Return True
        End Function

        ''' <summary>
        ''' Pause a room on the server's own decision (nobody connected - see
        ''' SttSuspendMonitor). Only the host resumes it (Jeremy, 2026-10-06).
        ''' </summary>
        Public Function AutoPause(roomId As String, reason As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing OrElse room.Config.IsPaused Then Return False
            room.Config.IsPaused = True
            AppLogger.Log(LogEvents.ROOM_PAUSED, $"Room '{room.Name}' paused=True by the server: {reason}")
            Return True
        End Function

        ''' <summary>
        ''' Add a virtual member to a room. Host only.
        ''' </summary>
        Public Function AddVirtualMember(roomId As String, name As String, language As String, requestingClientId As String) As VirtualMember
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return Nothing
            If Not IsHost(room, requestingClientId) Then Return Nothing
            Dim vm As New VirtualMember() With {
                .Id = "vm" & Guid.NewGuid().ToString("N").Substring(0, 8),
                .Name = If(name, "Guest"),
                .Language = If(language, "")
            }
            room.VirtualMembers.TryAdd(vm.Id, vm)
            room.TouchActivity()
            AppLogger.Log(LogEvents.ROOM_CLIENT_JOINED, $"Virtual member '{vm.Name}' ({vm.Language}) added to room '{room.Name}'")
            Return vm
        End Function

        ''' <summary>
        ''' Remove a virtual member from a room. Host only.
        ''' </summary>
        Public Function RemoveVirtualMember(roomId As String, vmId As String, requestingClientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False
            If Not IsHost(room, requestingClientId) Then Return False
            Dim removed As VirtualMember = Nothing
            Dim ok = room.VirtualMembers.TryRemove(vmId, removed)
            If ok Then
                room.TouchActivity()
                AppLogger.Log(LogEvents.ROOM_CLIENT_LEFT, $"Virtual member '{removed.Name}' removed from room '{room.Name}'")
            End If
            Return ok
        End Function

        ''' <summary>
        ''' Remove a client from a room.
        ''' </summary>
        Public Sub LeaveRoom(roomId As String, clientId As String)
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return
            Dim dummy As Byte
            room.ClientIds.TryRemove(clientId, dummy)
            room.TouchActivity()
            AppLogger.Log(LogEvents.ROOM_CLIENT_LEFT, $"Client {clientId} left room '{room.Name}' ({room.ClientCount} clients)")
        End Sub

        ''' <summary>
        ''' Close a room. Only the host can do this.
        ''' </summary>
        Public Function CloseRoom(roomId As String, requestingClientId As String) As Boolean
            Dim room = GetRoom(roomId)
            If room Is Nothing Then Return False

            ' Only the host can close. (An empty id used to mean "server-initiated", which
            ' let any request without a clientId end any room; the server's own closes go
            ' through CleanupIdleRooms, not here.)
            If Not IsHost(room, requestingClientId) Then Return False

            room.IsActive = False
            AppLogger.Log(LogEvents.ROOM_CLOSED, $"Room '{room.Name}' closed (id={room.Id})")
            Return True
        End Function

        ''' <summary>
        ''' Remove a client from all rooms they might be in.
        ''' Called when a WebSocket disconnects.
        ''' </summary>
        Public Sub RemoveClientFromAllRooms(clientId As String)
            For Each room In _rooms.Values
                If room.IsActive Then
                    Dim dummy As Byte
                    If room.ClientIds.TryRemove(clientId, dummy) Then
                        room.TouchActivity()
                    End If
                End If
            Next
        End Sub

        ''' <summary>
        ''' Clean up rooms that have been idle (no clients) beyond their timeout.
        ''' </summary>
        Private Sub CleanupIdleRooms()
            Dim now = DateTime.Now
            For Each room In _rooms.Values
                If Not room.IsActive Then Continue For

                If room.AutoCloseHours > 0 AndAlso (now - room.CreatedAt).TotalHours >= room.AutoCloseHours Then
                    room.IsActive = False
                    AppLogger.Log(LogEvents.ROOM_EXPIRED, $"Room '{room.Name}' auto-closed after {room.AutoCloseHours}h (template setting, {room.ClientCount} clients, id={room.Id})")
                    RaiseEvent RoomExpired(room.Id)
                    Continue For
                End If

                If room.ClientCount > 0 Then Continue For
                ' A conference room is never closed for being empty: it stays open until the
                ' host ends it or its template's AutoCloseHours (Jeremy, 6 and 18 Oct 2026).
                ' The 15-minute empty close ended a room created in the lobby with its QR on
                ' screen before anyone scanned it. An empty room is paused after 60 s
                ' (SttSuspendMonitor), so it uses no metered minutes.
                If room.Type = RoomType.Conference Then Continue For
                Dim idleMinutes = (now - room.LastActivityAt).TotalMinutes
                If idleMinutes >= room.Config.IdleTimeoutMinutes Then
                    room.IsActive = False
                    AppLogger.Log(LogEvents.ROOM_EXPIRED, $"Room '{room.Name}' auto-closed after {CInt(idleMinutes)}min idle (id={room.Id})")
                    RaiseEvent RoomExpired(room.Id)
                End If
            Next

            ' Purge inactive rooms older than 1 hour to free memory
            Dim cutoff = now.AddHours(-1)
            For Each kvp In _rooms
                If Not kvp.Value.IsActive AndAlso kvp.Value.LastActivityAt < cutoff Then
                    Dim removed As Room = Nothing
                    _rooms.TryRemove(kvp.Key, removed)
                End If
            Next
        End Sub

        Private Shared Function GenerateRoomId() As String
            ' Short, URL-safe ID — 6 chars from base36
            Dim chars = "abcdefghijklmnopqrstuvwxyz0123456789"
            Return New String(Enumerable.Range(0, 6).Select(Function(i) chars(Random.Shared.Next(chars.Length))).ToArray())
        End Function

    End Class

End Namespace
