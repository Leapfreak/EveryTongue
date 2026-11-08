Imports System.Text.Json
Imports Microsoft.AspNetCore.Builder
Imports Microsoft.AspNetCore.Http
Imports Microsoft.AspNetCore.Routing
Imports Microsoft.Extensions.DependencyInjection
Imports Microsoft.Extensions.Logging
Imports Microsoft.Extensions.Options
Imports EveryTongue.Server.Hubs
Imports EveryTongue.Services.Infrastructure
Imports EveryTongue.Services.Interfaces
Imports EveryTongue.Services.Audio
Imports EveryTongue.Services.Rooms
Imports EveryTongue.Services.Subtitle
Imports EveryTongue.Services.Tts
Imports QRCoder

Namespace Server
    Partial Public Module EndpointRegistration

        ''' <summary>Serialized speaker shape for a room's host panel. Serialized camelCase: {id, name}.</summary>
        Private Class SpeakerDto
            Public Property Id As String
            Public Property Name As String
        End Class

        ''' <summary>Speaker list for a room's host panel: the room template's speaker refs resolved to {id, name}.</summary>
        Private Function SpeakerListFor(room As Services.Rooms.Room) As SpeakerDto()
            Try
                Dim tpl = Services.Rooms.TemplateStore.Instance?.GetById(If(room.TemplateId, ""))
                If tpl?.SpeakerProfileIds Is Nothing Then Return Array.Empty(Of SpeakerDto)()
                Dim list As New List(Of SpeakerDto)
                For Each spId In tpl.SpeakerProfileIds
                    Dim sp = Services.Config.TemplateLibraryStore.Instance.GetSpeakerProfile(spId)
                    If sp IsNot Nothing Then list.Add(New SpeakerDto With {.Id = sp.Id, .Name = sp.Name})
                Next
                Return list.ToArray()
            Catch
                ' Speaker enumeration is optional decoration — empty list on failure.
                Return Array.Empty(Of SpeakerDto)()
            End Try
        End Function

        ''' <summary>The room's resolved Display template for web clients (Nothing = viewer defaults).</summary>
        Private Function DisplayFor(room As Services.Rooms.Room) As Object
            Dim d = room.Display
            If d Is Nothing Then Return Nothing
            Return New With {
                .bgColor = d.BgColor,
                .fgColor = d.FgColor,
                .fontFamily = d.FontFamily,
                .fontSize = d.FontSize,
                .fontBold = d.FontBold,
                .layout = d.Layout,
                .offeredLanguages = If(d.OfferedLanguages, New List(Of String)).ToArray()
            }
        End Function

        Private Sub MapControlEndpoint(app As IEndpointRouteBuilder)

            ' Admin remote control — /api/control?action=start|stop|restart|clear|status|tune|setsliders
            app.MapGet("/api/control", Function(context As HttpContext) As IResult
                                           Dim subtitleService = context.RequestServices.
                                               GetService(Of ISubtitleService)
                                           If subtitleService Is Nothing Then
                                               Return Results.Json(New With {.error = "service unavailable", .errorCode = "serviceUnavailable"})
                                           End If

                                           Dim action = context.Request.Query("action").FirstOrDefault()

                                           ' No action = status (same as legacy)
                                           If String.IsNullOrEmpty(action) OrElse
                                              action.Equals("status", StringComparison.OrdinalIgnoreCase) Then
                                               Return Results.Json(New With {
                                                   .live = subtitleService.IsLiveRunning,
                                                   .inputLang = If(subtitleService.InputLanguage, "")
                                               })
                                           End If

                                           ' Mutating actions require the admin PIN (?pin=). The UI always
                                           ' hid these behind the PIN, but the ENDPOINT was open — anyone on
                                           ' the LAN could stop the live service. Status stays open.
                                           Dim ctlOpts = context.RequestServices.GetService(Of IOptions(Of ServerOptions))
                                           Dim ctlPin = If(ctlOpts?.Value?.AdminPin, "")
                                           If Not String.IsNullOrEmpty(ctlPin) AndAlso
                                              Not CredentialOk(context, context.Request.Query("pin").ToString(), ctlPin) Then
                                               Return Results.Json(New With {.error = "invalid pin", .errorCode = "invalidPin"}, statusCode:=403)
                                           End If

                                           Select Case action.ToLower()
                                               Case "start", "stop", "restart", "clear"
                                                   RemoteCommandHandler?.Invoke(action.ToLower())
                                                   Return Results.Json(New With {
                                                       .ok = True,
                                                       .action = action.ToLower()
                                                   })

                                               Case "tune"
                                                   If subtitleService.TuneCallback IsNot Nothing Then
                                                       Dim json = subtitleService.TuneCallback.Invoke()
                                                       If json IsNot Nothing Then
                                                           Return Results.Text(json, "application/json")
                                                       End If
                                                   End If
                                                   Return Results.Json(New With {.error = "not available", .errorCode = "serviceUnavailable"})

                                               Case "setsliders"
                                                   Dim maxSeg = context.Request.Query("maxSeg").FirstOrDefault()
                                                   Dim vadSilence = context.Request.Query("vadSilence").FirstOrDefault()
                                                   If maxSeg IsNot Nothing AndAlso vadSilence IsNot Nothing Then
                                                       RemoteCommandHandler?.Invoke($"setSliders:{maxSeg},{vadSilence}")
                                                       Return Results.Json(New With {.ok = True})
                                                   End If
                                                   Return Results.Json(New With {.error = "missing params", .errorCode = "missingParams"})

                                               Case Else
                                                   Return Results.BadRequest(New With {.error = "unknown action", .errorCode = "unknownAction"})
                                           End Select
                                       End Function)
        End Sub

        ''' <summary>Serialized room-member shape for /api/rooms/{id}/members. Serialized camelCase: {clientId, displayName, language, virtual}.</summary>
        Private Class RoomMemberDto
            Public Property ClientId As String
            Public Property DisplayName As String
            Public Property Language As String
            Public Property [Virtual] As Boolean
        End Class

        Private Sub MapRoomEndpoints(app As IEndpointRouteBuilder)

            ' A room that closes itself (idle while empty, or the template's automatic
            ' close) gets the same ending as a host close: guests are told (feedback
            ' page) and the conference backend stops. Before 2026-10-06 an idle-expired
            ' room only went inactive, leaving its capture and STT session running.
            Dim expiryMgr = app.ServiceProvider.GetRequiredService(Of RoomManager)()
            Dim expiryHub = app.ServiceProvider.GetRequiredService(Of SubtitleHub)()
            AddHandler expiryMgr.RoomExpired,
                Sub(roomId As String)
                    Dim reached = expiryHub.BroadcastToRoom(roomId, "{""type"":""roomClosed""}", "")
                    AppLogger.Log(LogEvents.ROOM_CLOSED, $"roomClosed broadcast reached {reached} client(s) (id={roomId}, closed by the server)")
                    RoomClosedHandler?.Invoke(roomId)
                End Sub

            ' List public rooms (for lobby)
            app.MapGet("/api/rooms", Function(context As HttpContext) As Task
                                         ' Volunteer-gated (three-tier IA): guests never browse rooms —
                                         ' they arrive via room/template QR links. Open mode (no creator
                                         ' code configured) keeps the legacy public listing.
                                         If Not CreatorCodeOk(context) Then
                                             context.Response.StatusCode = 403
                                             Return context.Response.WriteAsJsonAsync(New With {.error = "creator code required", .errorCode = "creatorCodeRequired"})
                                         End If
                                         Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                         Dim rooms = mgr.GetPublicRooms()
                                         Dim result = rooms.Select(Function(r) New With {
                                             .id = r.Id,
                                             .name = r.Name,
                                             .type = r.Type.ToString().ToLower(),
                                             .clients = r.ClientCount,
                                             .createdAt = r.CreatedAt
                                         }).ToArray()
                                         Return context.Response.WriteAsJsonAsync(result)
                                     End Function)

            ' Get a specific room (works for both public and private — you need the ID)
            ' Optional ?clientId= param tells the client if they are the host.
            app.MapGet("/api/rooms/{id}", Function(id As String, context As HttpContext) As Task
                                               Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                               Dim room = mgr.GetRoom(id)
                                               If room Is Nothing Then
                                                   ' Distinguish "recently closed" (Room lingers ~1h) from
                                                   ' never-existed: the roomClosed WS broadcast is one-shot
                                                   ' and phones drop sockets constantly (screen lock, WiFi
                                                   ' power-save) — 2026-08-02 field logs show a guest whose
                                                   ' socket died 5s BEFORE the host pressed close, so the
                                                   ' broadcast reached nobody. 410 Gone lets a reconnecting
                                                   ' client discover the closure (and show the feedback
                                                   ' page); old cached clients ignore non-404 and behave no
                                                   ' worse than before.
                                                   Dim closedRoom = mgr.GetRoomIncludingClosed(id)
                                                   If closedRoom IsNot Nothing Then
                                                       context.Response.StatusCode = 410
                                                       Return context.Response.WriteAsJsonAsync(New With {
                                                           .closed = True,
                                                           .id = closedRoom.Id,
                                                           .name = closedRoom.Name,
                                                           .type = closedRoom.Type.ToString().ToLower()})
                                                   End If
                                                   context.Response.StatusCode = 404
                                                   Return context.Response.WriteAsJsonAsync(New With {.error = "Room not found", .errorCode = "roomNotFound"})
                                               End If
                                               Dim clientId = If(context.Request.Query("clientId").FirstOrDefault(), "")
                                               Dim isHost = RoomManager.IsHost(room, clientId)
                                               Return context.Response.WriteAsJsonAsync(New With {
                                                   .id = room.Id,
                                                   .name = room.Name,
                                                   .type = room.Type.ToString().ToLower(),
                                                   .visibility = room.Visibility.ToString().ToLower(),
                                                   .clients = room.ClientCount,
                                                   .createdAt = room.CreatedAt,
                                                   .paused = room.Config.IsPaused,
                                                   .isHost = isHost,
                                                   .isLocked = room.IsLocked,
                                                   .pttMode = room.Config.PttMode,
                                                   .scriptureVocab = room.Config.ScriptureVocab,
                                                   .sourceLang = room.SourceLang,
                                                   .audioSource = room.AudioSource,
                                                   .webMicRaw = room.WebMicRaw,
                                                   .maxSegmentSec = room.MaxSegmentSec,
                                                   .vadSilenceMs = room.VadSilenceMs,
                                                   .beamSize = room.BeamSize,
                                                   .initialPrompt = room.InitialPrompt,
                                                   .activeSpeakerId = room.ActiveSpeakerId,
                                                   .mode = room.Mode,
                                                   .speakers = SpeakerListFor(room),
                                                   .display = DisplayFor(room)
                                               })
                                           End Function)

            ' Create a room — returns hostToken for reconnection
            app.MapPost("/api/rooms", Async Function(context As HttpContext) As Task
                                           Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                           Dim doc As JsonDocument = Nothing
                                           Try
                                               doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                               Dim root = doc.RootElement
                                               Dim name = ""
                                               Dim nameProp As JsonElement = Nothing
                                               Dim typeProp As JsonElement = Nothing
                                               Dim visProp As JsonElement = Nothing
                                               Dim hostId = ""

                                               If root.TryGetProperty("name", nameProp) Then name = If(nameProp.GetString(), "")
                                               Dim roomType As RoomType = RoomType.Conference
                                               If root.TryGetProperty("type", typeProp) Then
                                                   Dim typeStr = If(typeProp.GetString(), "")
                                                   Select Case typeStr.ToLower()
                                                       Case "conversation" : roomType = RoomType.Conversation
                                                       Case "workroom" : roomType = RoomType.Workroom
                                                       Case "dictation" : roomType = RoomType.Dictation
                                                       Case Else : roomType = RoomType.Conference
                                                   End Select
                                               End If
                                               Dim visibility As RoomVisibility = If(roomType = RoomType.Conversation OrElse roomType = RoomType.Dictation,
                                                   RoomVisibility.Private, RoomVisibility.Public)
                                               If root.TryGetProperty("visibility", visProp) Then
                                                   Dim visStr = If(visProp.GetString(), "")
                                                   If visStr.ToLower() = "private" Then visibility = RoomVisibility.Private
                                                   If visStr.ToLower() = "public" Then visibility = RoomVisibility.Public
                                               End If
                                               Dim hostProp As JsonElement = Nothing
                                               If root.TryGetProperty("hostClientId", hostProp) Then hostId = If(hostProp.GetString(), "")

                                               ' Conversation rooms need one-shot /transcribe (whisper-family engine
                                               ' with a model on disk) — streaming engines can't serve it, and Lite
                                               ' ships no models. Fail LOUD instead of minting a room that silently
                                               ' transcribes nothing.
                                               Dim capOpts = context.RequestServices.GetService(Of IOptions(Of ServerOptions))
                                               If roomType = RoomType.Conversation AndAlso
                                                  Not TranscribeCapable(If(capOpts?.Value, New ServerOptions())) Then
                                                   context.Response.StatusCode = 409
                                                   Await context.Response.WriteAsJsonAsync(New With {
                                                       .error = "This server has no offline speech model, so conversation rooms can't transcribe. Use a conference or dictation room instead.",
                                                       .errorCode = "noOfflineSttModel"})
                                                   Return
                                               End If

                                               ' Volunteer-tier gate: when a CreatorCode is configured, ad-hoc room
                                               ' creation requires it (guests join rooms; they don't mint them —
                                               ' each room is an engine session on the operator's API keys).
                                               ' Enforced HERE, not just hidden in the lobby UI.
                                               Dim gateOpts = context.RequestServices.GetService(Of IOptions(Of ServerOptions))
                                               Dim gateCode = If(gateOpts?.Value?.CreatorCode, "")
                                               If Not String.IsNullOrEmpty(gateCode) Then
                                                   Dim ccProp As JsonElement = Nothing
                                                   Dim supplied = If(root.TryGetProperty("creatorCode", ccProp), If(ccProp.GetString(), ""), "")
                                                   ' Rate-limited (shared per-IP window with the other credential gates).
                                                   If Not CredentialOk(context, supplied, gateCode) Then
                                                       context.Response.StatusCode = 403
                                                       Await context.Response.WriteAsJsonAsync(New With {.error = "creator code required", .errorCode = "creatorCodeRequired"})
                                                       Return
                                                   End If
                                               End If

                                               ' Optional per-room translation engine (conversation rooms); "" = global default.
                                               Dim engProp As JsonElement = Nothing
                                               Dim translationEngine = ""
                                               If root.TryGetProperty("translationEngine", engProp) Then translationEngine = If(engProp.GetString(), "")

                                               Dim room = mgr.CreateRoom(name, roomType, visibility, hostId, "", translationEngine)

                                               If roomType = RoomType.Dictation Then
                                                   ' Web-mic is the only audio source a dictation room has. sourceLang
                                                   ' is optional (kept for API compat): the creator picks their language
                                                   ' on room entry, which retunes the pipeline in-place.
                                                   If String.IsNullOrEmpty(room.Name) Then room.Name = LanguagePackService.Instance.GetString("Room_DefaultDictation")
                                                   room.AudioSource = "web"
                                                   Dim slProp As JsonElement = Nothing
                                                   If root.TryGetProperty("sourceLang", slProp) Then
                                                       room.SourceLang = If(slProp.GetString(), "auto")
                                                   End If
                                                   DictationRoomCreatedHandler?.Invoke(room.Id)
                                               End If
                                               context.Response.StatusCode = 201
                                               Await context.Response.WriteAsJsonAsync(New With {
                                                   .id = room.Id,
                                                   .name = room.Name,
                                                   .type = room.Type.ToString().ToLower(),
                                                   .visibility = room.Visibility.ToString().ToLower(),
                                                   .hostToken = room.HostToken
                                               })
                                           Catch ex As Exception
                                               AppLogger.Log(LogEvents.SERVER_ERROR, $"room create failed (returned 400): {ex.Message}")
                                               context.Response.StatusCode = 400
                                               context.Response.WriteAsync("{""error"":""Invalid request"",""errorCode"":""invalidRequest""}").Wait()
                                           Finally
                                               doc?.Dispose()
                                           End Try
                                       End Function)

            ' List selectable translation engines (for the lobby's per-room engine picker).
            ' Excludes inline engines (they only work inside a matching STT session).
            app.MapGet("/api/translation-engines", Function(context As HttpContext) As Task
                                                       Dim engines = Services.Translation.TranslationBackendRegistry.GetAll().
                                                           Where(Function(e) String.IsNullOrEmpty(e.InlineWithStt)).
                                                           Select(Function(e) New With {
                                                               .key = e.Key,
                                                               .name = e.DisplayName,
                                                               .offline = Services.Translation.TranslationBackendRegistry.IsOfflineEngine(e.Key)
                                                           }).ToList()
                                                       Return context.Response.WriteAsJsonAsync(engines)
                                                   End Function)

            ' Close a room — broadcasts roomClosed to all clients
            app.MapDelete("/api/rooms/{id}", Function(id As String, context As HttpContext) As Task
                                                  Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                  Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                  Dim clientId = context.Request.Query("clientId").FirstOrDefault()
                                                  Dim ok = mgr.CloseRoom(id, If(clientId, ""))
                                                  If Not ok Then
                                                      context.Response.StatusCode = 403
                                                      Return context.Response.WriteAsJsonAsync(New With {.error = "Not authorized or room not found", .errorCode = "notAuthorized"})
                                                  End If
                                                  ' Broadcast roomClosed to all room members — the reach count in
                                                  ' the log is the field evidence for whether phones were told.
                                                  Dim reached = hub.BroadcastToRoom(id, "{""type"":""roomClosed""}", "")
                                                  AppLogger.Log(LogEvents.ROOM_CLOSED, $"roomClosed broadcast reached {reached} client(s) (id={id})")
                                                  ' Stop conference backend if any
                                                  RoomClosedHandler?.Invoke(id)
                                                  Return context.Response.WriteAsJsonAsync(New With {.ok = True})
                                              End Function)

            ' Audience feedback after a CONFERENCE room closed. Arrives after the
            ' close, so it validates against GetRoomIncludingClosed — the Room
            ' object lingers ~1h before purge, which bounds the feedback window
            ' and blocks junk POSTs to ids that never existed. One submission
            ' per client (Room.FeedbackClientIds). The log line IS the product:
            ' event 5109 in the session log, reviewed after each service.
            app.MapPost("/api/rooms/{id}/feedback", Async Function(id As String, context As HttpContext) As Task
                                                        Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                        Dim room = mgr.GetRoomIncludingClosed(id)
                                                        Dim rating = 0
                                                        Dim comment = ""
                                                        Dim lang = ""
                                                        Dim clientId = ""
                                                        Dim err As String = Nothing
                                                        Dim errCode As String = Nothing
                                                        If room Is Nothing OrElse room.Type <> RoomType.Conference Then
                                                            err = "Room not found" : errCode = "roomNotFound"
                                                        Else
                                                            Try
                                                                Using doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                                    Dim root = doc.RootElement
                                                                    Dim el As JsonElement = Nothing
                                                                    If root.TryGetProperty("rating", el) AndAlso el.ValueKind = JsonValueKind.Number Then rating = el.GetInt32()
                                                                    If root.TryGetProperty("comment", el) AndAlso el.ValueKind = JsonValueKind.String Then comment = If(el.GetString(), "")
                                                                    If root.TryGetProperty("lang", el) AndAlso el.ValueKind = JsonValueKind.String Then lang = If(el.GetString(), "")
                                                                    If root.TryGetProperty("clientId", el) AndAlso el.ValueKind = JsonValueKind.String Then clientId = If(el.GetString(), "")
                                                                End Using
                                                            Catch
                                                                err = "Bad request" : errCode = "badRequest"
                                                            End Try
                                                        End If
                                                        If err Is Nothing AndAlso (rating < 1 OrElse rating > 5) Then err = "Bad rating" : errCode = "badRating"
                                                        If err Is Nothing AndAlso String.IsNullOrEmpty(clientId) Then err = "Missing clientId" : errCode = "missingClientId"
                                                        If err Is Nothing AndAlso Not room.FeedbackClientIds.TryAdd(clientId, 0) Then err = "Already submitted" : errCode = "alreadySubmitted"
                                                        If err IsNot Nothing Then
                                                            context.Response.StatusCode = 400
                                                            Await context.Response.WriteAsJsonAsync(New With {.ok = False, .error = err, .errorCode = errCode})
                                                            Return
                                                        End If
                                                        ' One log line: collapse whitespace/newlines, cap lengths.
                                                        comment = System.Text.RegularExpressions.Regex.Replace(comment.Trim(), "\s+", " ")
                                                        If comment.Length > 500 Then comment = comment.Substring(0, 500)
                                                        lang = System.Text.RegularExpressions.Regex.Replace(If(lang, ""), "[^\w-]", "")
                                                        If lang.Length > 20 Then lang = lang.Substring(0, 20)
                                                        Dim shortClient = If(clientId.Length > 8, clientId.Substring(0, 8), clientId)
                                                        ' Device tag comes from the request's own User-Agent (no client
                                                        ' payload, no spoofing surface) via the same parser that labels
                                                        ' subtitle connections ("Android 10 / Chrome").
                                                        Dim ua = SubtitleService.ParseUserAgent(context.Request.Headers.UserAgent.ToString())
                                                        AppLogger.Log(LogEvents.ROOM_FEEDBACK,
                                                            $"room={id} name='{room.Name}' rating={rating}/5 lang={lang} device='{ua}' client={shortClient} comment=""{comment}""")
                                                        Await context.Response.WriteAsJsonAsync(New With {.ok = True})
                                                    End Function)

            ' QR code PNG for a room join URL
            app.MapGet("/api/rooms/{id}/qr", Function(id As String, context As HttpContext) As IResult
                                                  Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                  Dim room = mgr.GetRoom(id)
                                                  If room Is Nothing Then
                                                      Return Results.NotFound(New With {.error = "Room not found", .errorCode = "roomNotFound"})
                                                  End If
                                                  ' The QR must encode an address PHONES can reach. Request.Host is
                                                  ' whatever the operator's browser used — correct on a LAN IP, but
                                                  ' "localhost" poisons the QR (each phone would dial itself).
                                                  ' EVERYTONGUE_PUBLIC_HOST (host[:port]) wins when set; else prefer
                                                  ' the request host unless it's loopback, falling back to it anyway.
                                                  Dim scheme = If(context.Request.IsHttps, "https", "http")
                                                  Dim host = PublicHostFor(context)
                                                  Dim joinUrl = $"{scheme}://{host}/index.html?room={id}"
                                                  Dim pngBytes = GenerateQrPng(joinUrl)
                                                  Return Results.File(pngBytes, "image/png", $"room-{id}.png")
                                              End Function)

            ' Claim host via stored token or admin PIN
            app.MapPost("/api/rooms/{id}/claim-host", Async Function(id As String, context As HttpContext) As Task
                                                            Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                            Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                            Dim opts = context.RequestServices.GetService(Of IOptions(Of ServerOptions))
                                                            Dim serverOpts = If(opts?.Value, New ServerOptions())
                                                            Dim doc As JsonDocument = Nothing
                                                            Dim ok = False
                                                            Dim failed = False
                                                            Dim previousHostId = ""
                                                            Try
                                                                doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                                Dim root = doc.RootElement
                                                                Dim tokenProp As JsonElement = Nothing
                                                                Dim cidProp As JsonElement = Nothing
                                                                Dim pinProp As JsonElement = Nothing
                                                                Dim hostToken = ""
                                                                Dim clientId = ""
                                                                Dim pin = ""
                                                                If root.TryGetProperty("hostToken", tokenProp) Then hostToken = If(tokenProp.GetString(), "")
                                                                If root.TryGetProperty("clientId", cidProp) Then clientId = If(cidProp.GetString(), "")
                                                                If root.TryGetProperty("pin", pinProp) Then pin = If(pinProp.GetString(), "")
                                                                Dim adminPinValid = Not String.IsNullOrEmpty(pin) AndAlso
                                                                                    Not String.IsNullOrEmpty(serverOpts.AdminPin) AndAlso
                                                                                    CredentialOk(context, pin, serverOpts.AdminPin)
                                                                ok = mgr.ClaimHost(id, hostToken, clientId, adminPinValid, previousHostId)
                                                                ' The displaced host client (another tab, or a stale connection)
                                                                ' must drop its host UI - otherwise it keeps a host panel whose
                                                                ' calls now fail with 403.
                                                                If ok AndAlso previousHostId <> "" Then hub.SendToClient(previousHostId, "{""type"":""hostLost""}")
                                                            Catch ex As Exception
                                                                AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/claim-host error: {ex.Message}")
                                                                failed = True
                                                            Finally
                                                                doc?.Dispose()
                                                            End Try
                                                            If failed Then context.Response.StatusCode = 400
                                                            Await context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                        End Function)

            ' Kick a client from a room (host only)
            app.MapPost("/api/rooms/{id}/kick", Async Function(id As String, context As HttpContext) As Task
                                                      Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                      Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                      Dim doc As JsonDocument = Nothing
                                                      Dim ok = False
                                                      Dim failed = False
                                                      Try
                                                          doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                          Dim root = doc.RootElement
                                                          Dim targetProp As JsonElement = Nothing
                                                          Dim reqProp As JsonElement = Nothing
                                                          Dim targetClientId = ""
                                                          Dim requestingClientId = ""
                                                          If root.TryGetProperty("clientId", targetProp) Then targetClientId = If(targetProp.GetString(), "")
                                                          If root.TryGetProperty("requestingClientId", reqProp) Then requestingClientId = If(reqProp.GetString(), "")
                                                          ok = mgr.KickClient(id, targetClientId, requestingClientId)
                                                          If ok Then
                                                              hub.SendToClient(targetClientId, "{""type"":""kicked""}")
                                                              hub.BroadcastToRoom(id, "{""type"":""memberLeft"",""clientId"":""" & targetClientId & """}", "")
                                                          End If
                                                      Catch ex As Exception
                                                          AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/kick error: {ex.Message}")
                                                          failed = True
                                                      Finally
                                                          doc?.Dispose()
                                                      End Try
                                                      If failed Then context.Response.StatusCode = 400
                                                      Await context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                  End Function)

            ' Lock/unlock a room (host only)
            app.MapPost("/api/rooms/{id}/lock", Async Function(id As String, context As HttpContext) As Task
                                                      Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                      Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                      Dim doc As JsonDocument = Nothing
                                                      Dim ok = False
                                                      Dim failed = False
                                                      Try
                                                          doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                          Dim root = doc.RootElement
                                                          Dim lockedProp As JsonElement = Nothing
                                                          Dim reqProp As JsonElement = Nothing
                                                          Dim locked = False
                                                          Dim requestingClientId = ""
                                                          If root.TryGetProperty("locked", lockedProp) Then locked = lockedProp.GetBoolean()
                                                          If root.TryGetProperty("requestingClientId", reqProp) Then requestingClientId = If(reqProp.GetString(), "")
                                                          ok = mgr.SetLocked(id, locked, requestingClientId)
                                                          If ok Then
                                                              hub.BroadcastToRoom(id, "{""type"":""roomLocked"",""locked"":" & If(locked, "true", "false") & "}", "")
                                                          End If
                                                      Catch ex As Exception
                                                          AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/lock error: {ex.Message}")
                                                          failed = True
                                                      Finally
                                                          doc?.Dispose()
                                                      End Try
                                                      If failed Then context.Response.StatusCode = 400
                                                      Await context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                  End Function)

            ' Set PTT mode for a room (host only)
            app.MapPost("/api/rooms/{id}/ptt-mode", Async Function(id As String, context As HttpContext) As Task
                                                          Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                          Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                          Dim doc As JsonDocument = Nothing
                                                          Dim ok = False
                                                          Dim failed = False
                                                          Try
                                                              doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                              Dim root = doc.RootElement
                                                              Dim modeProp As JsonElement = Nothing
                                                              Dim reqProp As JsonElement = Nothing
                                                              Dim mode = "hold"
                                                              Dim requestingClientId = ""
                                                              If root.TryGetProperty("mode", modeProp) Then mode = If(modeProp.GetString(), "hold")
                                                              If root.TryGetProperty("requestingClientId", reqProp) Then requestingClientId = If(reqProp.GetString(), "")
                                                              ok = mgr.SetPttMode(id, mode, requestingClientId)
                                                              If ok Then
                                                                  hub.BroadcastToRoom(id, "{""type"":""pttModeChanged"",""mode"":""" & mode & """}", "")
                                                              End If
                                                          Catch ex As Exception
                                                              AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/ptt-mode error: {ex.Message}")
                                                              failed = True
                                                          Finally
                                                              doc?.Dispose()
                                                          End Try
                                                          If failed Then context.Response.StatusCode = 400
                                                          Await context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                      End Function)

            ' Scope the STT biblical vocab to the detected scripture book (host only, conference rooms)
            app.MapPost("/api/rooms/{id}/scripture-vocab", Async Function(id As String, context As HttpContext) As Task
                                                               Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                               Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                               Dim doc As JsonDocument = Nothing
                                                               Dim ok = False
                                                               Dim failed = False
                                                               Try
                                                                   doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                                   Dim root = doc.RootElement
                                                                   Dim enabledProp As JsonElement = Nothing
                                                                   Dim reqProp As JsonElement = Nothing
                                                                   Dim enabled = False
                                                                   Dim requestingClientId = ""
                                                                   If root.TryGetProperty("enabled", enabledProp) Then enabled = (enabledProp.ValueKind = JsonValueKind.True)
                                                                   If root.TryGetProperty("requestingClientId", reqProp) Then requestingClientId = If(reqProp.GetString(), "")
                                                                   ok = mgr.SetScriptureVocab(id, enabled, requestingClientId)
                                                                   If ok Then
                                                                       hub.BroadcastToRoom(id, "{""type"":""scriptureVocabChanged"",""enabled"":" & If(enabled, "true", "false") & "}", "")
                                                                       ScriptureVocabHandler?.Invoke(id, enabled)
                                                                   End If
                                                               Catch ex As Exception
                                                                   AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/scripture-vocab error: {ex.Message}")
                                                                   failed = True
                                                               Finally
                                                                   doc?.Dispose()
                                                               End Try
                                                               If failed Then context.Response.StatusCode = 400
                                                               Await context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                           End Function)

            ' Clear every client's captions in the room back to empty (host only)
            app.MapPost("/api/rooms/{id}/clear", Async Function(id As String, context As HttpContext) As Task
                                                       Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                       Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                       Dim doc As JsonDocument = Nothing
                                                       Dim ok = False
                                                       Dim failed = False
                                                       Try
                                                           doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                           Dim reqProp As JsonElement = Nothing
                                                           Dim requestingClientId = ""
                                                           If doc.RootElement.TryGetProperty("requestingClientId", reqProp) Then requestingClientId = If(reqProp.GetString(), "")
                                                           Dim room = mgr.GetRoom(id)
                                                           If RoomManager.IsHost(room, requestingClientId) Then
                                                               hub.BroadcastToRoom(id, "{""type"":""clear""}", "")
                                                               ok = True
                                                           End If
                                                       Catch ex As Exception
                                                           AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/clear error: {ex.Message}")
                                                           failed = True
                                                       Finally
                                                           doc?.Dispose()
                                                       End Try
                                                       If failed Then context.Response.StatusCode = 400
                                                       Await context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                   End Function)

            ' Pause/resume commit broadcasting (host only)
            app.MapPost("/api/rooms/{id}/pause", Async Function(id As String, context As HttpContext) As Task
                                                       Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                       Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                       Dim doc As JsonDocument = Nothing
                                                       Dim ok = False
                                                       Dim failed = False
                                                       Try
                                                           doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                           Dim root = doc.RootElement
                                                           Dim pausedProp As JsonElement = Nothing
                                                           Dim reqProp As JsonElement = Nothing
                                                           Dim paused = False
                                                           Dim requestingClientId = ""
                                                           If root.TryGetProperty("paused", pausedProp) Then paused = pausedProp.GetBoolean()
                                                           If root.TryGetProperty("requestingClientId", reqProp) Then requestingClientId = If(reqProp.GetString(), "")
                                                           ok = mgr.SetPaused(id, paused, requestingClientId)
                                                           If ok Then
                                                               hub.BroadcastToRoom(id, "{""type"":""pauseStateChanged"",""paused"":" & If(paused, "true", "false") & "}", "")
                                                               ' Reset the STT per-speaker pace auto-tune on pause (context change).
                                                               RoomPausedHandler?.Invoke(id, paused)
                                                           End If
                                                       Catch ex As Exception
                                                           AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/pause error: {ex.Message}")
                                                           failed = True
                                                       Finally
                                                           doc?.Dispose()
                                                       End Try
                                                       If failed Then context.Response.StatusCode = 400
                                                       Await context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                   End Function)

            ' Get room members (clients + virtual members)
            app.MapGet("/api/rooms/{id}/members", Function(id As String, context As HttpContext) As Task
                                                        Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                        Dim subtitleSvc = TryCast(context.RequestServices.GetRequiredService(Of ISubtitleService)(), SubtitleService)
                                                        Dim room = mgr.GetRoom(id)
                                                        If room Is Nothing Then
                                                            context.Response.StatusCode = 404
                                                            Return context.Response.WriteAsJsonAsync(New With {.error = "Room not found", .errorCode = "roomNotFound"})
                                                        End If
                                                        Dim members As New List(Of RoomMemberDto)()
                                                        ' Real clients
                                                        For Each cid In room.ClientIds.Keys
                                                            Dim client = subtitleSvc?.GetClient(cid)
                                                            If client IsNot Nothing Then
                                                                members.Add(New RoomMemberDto With {
                                                                    .ClientId = cid,
                                                                    .DisplayName = If(String.IsNullOrEmpty(client.DisplayName), "Guest", client.DisplayName),
                                                                    .Language = If(client.Language, ""),
                                                                    .Virtual = False
                                                                })
                                                            End If
                                                        Next
                                                        ' Virtual members
                                                        For Each vm In room.VirtualMembers.Values
                                                            members.Add(New RoomMemberDto With {
                                                                .ClientId = vm.Id,
                                                                .DisplayName = vm.Name,
                                                                .Language = If(vm.Language, ""),
                                                                .Virtual = True
                                                            })
                                                        Next
                                                        Return context.Response.WriteAsJsonAsync(members)
                                                    End Function)

            ' The room's current reading position (last detected book/chapter/verse)
            ' — the Bible button's "reopen where the reading is" fallback for a
            ' viewer with no panel history of their own. 404 = no fresh position.
            app.MapGet("/api/rooms/{id}/reading", Function(id As String, context As HttpContext) As Task
                                                      Dim subtitleSvc = TryCast(context.RequestServices.GetRequiredService(Of ISubtitleService)(), SubtitleService)
                                                      Dim pos = subtitleSvc?.ReadingPosition(id)
                                                      If pos Is Nothing Then
                                                          context.Response.StatusCode = 404
                                                          Return context.Response.WriteAsJsonAsync(New With {.error = "No reading position", .errorCode = "noReadingPosition"})
                                                      End If
                                                      Return context.Response.WriteAsJsonAsync(pos)
                                                  End Function)

            ' Add a virtual member (host only)
            app.MapPost("/api/rooms/{id}/virtual-members", Async Function(id As String, context As HttpContext) As Task
                                                                 Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                                 Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                                 Dim doc As JsonDocument = Nothing
                                                                 Dim vm As VirtualMember = Nothing
                                                                 Dim failed = False
                                                                 Dim notAuth = False
                                                                 Try
                                                                     doc = Await JsonDocument.ParseAsync(context.Request.Body)
                                                                     Dim root = doc.RootElement
                                                                     Dim nameProp As JsonElement = Nothing
                                                                     Dim langProp As JsonElement = Nothing
                                                                     Dim reqProp As JsonElement = Nothing
                                                                     Dim vmName = ""
                                                                     Dim vmLang = ""
                                                                     Dim requestingClientId = ""
                                                                     If root.TryGetProperty("name", nameProp) Then vmName = If(nameProp.GetString(), "")
                                                                     If root.TryGetProperty("language", langProp) Then vmLang = If(langProp.GetString(), "")
                                                                     If root.TryGetProperty("requestingClientId", reqProp) Then requestingClientId = If(reqProp.GetString(), "")
                                                                     vm = mgr.AddVirtualMember(id, vmName, vmLang, requestingClientId)
                                                                     If vm Is Nothing Then notAuth = True
                                                                     If vm IsNot Nothing Then
                                                                         hub.BroadcastToRoom(id, "{""type"":""virtualMemberAdded"",""id"":""" & vm.Id & """,""name"":" & SubtitleService.EscapeJson(vm.Name) & ",""language"":""" & If(vm.Language, "") & """}", "")
                                                                     End If
                                                                 Catch ex As Exception
                                                                     AppLogger.Log(LogEvents.SERVER_ERROR, $"/rooms/{id}/virtual-members error: {ex.Message}")
                                                                     failed = True
                                                                 Finally
                                                                     doc?.Dispose()
                                                                 End Try
                                                                 If failed Then
                                                                     context.Response.StatusCode = 400
                                                                     Await context.Response.WriteAsJsonAsync(New With {.error = "Invalid request", .errorCode = "invalidRequest"})
                                                                 ElseIf notAuth Then
                                                                     context.Response.StatusCode = 403
                                                                     Await context.Response.WriteAsJsonAsync(New With {.error = "Not authorized", .errorCode = "notAuthorized"})
                                                                 Else
                                                                     context.Response.StatusCode = 201
                                                                     Await context.Response.WriteAsJsonAsync(New With {
                                                                         .id = vm.Id,
                                                                         .name = vm.Name,
                                                                         .language = vm.Language
                                                                     })
                                                                 End If
                                                             End Function)

            ' Remove a virtual member (host only)
            app.MapDelete("/api/rooms/{id}/virtual-members/{vmId}", Function(id As String, vmId As String, context As HttpContext) As Task
                                                                          Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                                                          Dim hub = context.RequestServices.GetRequiredService(Of SubtitleHub)()
                                                                          Dim requestingClientId = If(context.Request.Query("requestingClientId").FirstOrDefault(), "")
                                                                          Dim ok = mgr.RemoveVirtualMember(id, vmId, requestingClientId)
                                                                          If ok Then
                                                                              hub.BroadcastToRoom(id, "{""type"":""virtualMemberRemoved"",""id"":""" & vmId & """}", "")
                                                                          End If
                                                                          If Not ok Then
                                                                              context.Response.StatusCode = 403
                                                                          End If
                                                                          Return context.Response.WriteAsJsonAsync(New With {.ok = ok})
                                                                      End Function)

            ' List all rooms (server dashboard — includes private rooms)
            app.MapGet("/api/rooms/all", Function(context As HttpContext) As Task
                                              Dim mgr = context.RequestServices.GetRequiredService(Of RoomManager)()
                                              Dim rooms = mgr.GetAllRooms()
                                              Dim result = rooms.Select(Function(r) New With {
                                                  .id = r.Id,
                                                  .name = r.Name,
                                                  .type = r.Type.ToString().ToLower(),
                                                  .visibility = r.Visibility.ToString().ToLower(),
                                                  .clients = r.ClientCount,
                                                  .createdAt = r.CreatedAt
                                              }).ToArray()
                                              Return context.Response.WriteAsJsonAsync(result)
                                          End Function)

            ' Translate text on demand (shared-device clients translate cached messages on identity switch)
            app.MapPost("/api/translate", Async Function(context As HttpContext) As Task
                                              Dim translationSvc = context.RequestServices.GetService(Of ITranslationService)()
                                              If translationSvc Is Nothing Then
                                                  context.Response.StatusCode = 503
                                                  Await context.Response.WriteAsJsonAsync(New With {.error = "Translation not available", .errorCode = "translationUnavailable"})
                                                  Return
                                              End If

                                              Dim body As JsonElement = Nothing
                                              Dim parseOk = True
                                              Try
                                                  body = Await JsonSerializer.DeserializeAsync(Of JsonElement)(context.Request.Body)
                                              Catch
                                                  ' Malformed JSON — handled just below via parseOk.
                                                  parseOk = False
                                              End Try
                                              If Not parseOk Then
                                                  context.Response.StatusCode = 400
                                                  Await context.Response.WriteAsJsonAsync(New With {.error = "Invalid JSON", .errorCode = "invalidJson"})
                                                  Return
                                              End If

                                              Dim textProp As JsonElement = Nothing
                                              Dim srcProp As JsonElement = Nothing
                                              Dim tgtProp As JsonElement = Nothing
                                              If Not body.TryGetProperty("text", textProp) OrElse
                                                 Not body.TryGetProperty("sourceLang", srcProp) OrElse
                                                 Not body.TryGetProperty("targetLang", tgtProp) Then
                                                  context.Response.StatusCode = 400
                                                  Await context.Response.WriteAsJsonAsync(New With {.error = "Missing text, sourceLang, or targetLang", .errorCode = "missingTranslateParams"})
                                                  Return
                                              End If

                                              Dim text = If(textProp.GetString(), "")
                                              Dim sourceLang = If(srcProp.GetString(), "")
                                              Dim targetLang = If(tgtProp.GetString(), "")

                                              If String.IsNullOrEmpty(text) OrElse String.IsNullOrEmpty(sourceLang) OrElse String.IsNullOrEmpty(targetLang) Then
                                                  context.Response.StatusCode = 400
                                                  Await context.Response.WriteAsJsonAsync(New With {.error = "Empty text, sourceLang, or targetLang", .errorCode = "emptyTranslateParams"})
                                                  Return
                                              End If

                                              If sourceLang = targetLang Then
                                                  Await context.Response.WriteAsJsonAsync(New With {.text = text})
                                                  Return
                                              End If

                                              Dim translated = text
                                              Dim translateOk = True
                                              Try
                                                  Dim results = Await translationSvc.TranslateAsync(
                                                      text, sourceLang, New List(Of String) From {targetLang}, context.RequestAborted)
                                                  If results IsNot Nothing AndAlso results.ContainsKey(targetLang) Then
                                                      translated = results(targetLang)
                                                  End If
                                              Catch ex As Exception
                                                  AppLogger.Log(LogEvents.SERVER_ERROR, $"room one-shot translate failed: {ex.Message}")
                                                  translateOk = False
                                              End Try
                                              If Not translateOk Then
                                                  context.Response.StatusCode = 500
                                                  Await context.Response.WriteAsJsonAsync(New With {.error = "Translation failed", .errorCode = "translationFailed"})
                                                  Return
                                              End If
                                              Await context.Response.WriteAsJsonAsync(New With {.text = translated})
                                          End Function)

        End Sub

    End Module
End Namespace
