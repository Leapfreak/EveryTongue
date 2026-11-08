Imports System.Collections.Concurrent

Namespace Services.Rooms

    Public Enum RoomType
        Conference
        Conversation
        Workroom
        ''' <summary>Single-user speech-to-text editor: a private room whose view is a
        ''' textarea instead of subtitles. Web-mic source; engine from global config.</summary>
        Dictation
    End Enum

    Public Enum RoomVisibility
        [Public]
        [Private]
    End Enum

    Public Class RoomConfig
        Public Property WhisperModel As String = "medium"
        Public Property TtsEnabled As Boolean = True
        Public Property RetainTranscript As Boolean = True
        Public Property IdleTimeoutMinutes As Integer = 15
        ''' <summary>PTT mode: "hold" (default) or "toggle".</summary>
        Public Property PttMode As String = "hold"
        ''' <summary>When True, commits are blocked from being broadcast to room clients.</summary>
        Public Property IsPaused As Boolean = False
        ''' <summary>When True, a detected scripture book scopes the STT biblical vocab to that
        ''' book's names. Off by default: on Speechmatics each book change reconnects the
        ''' session and pauses the captions for several seconds.</summary>
        Public Property ScriptureVocab As Boolean = False
    End Class

    ''' <summary>
    ''' A virtual member represents a person without a phone on a shared device.
    ''' </summary>
    Public Class VirtualMember
        Public Property Id As String
        Public Property Name As String
        Public Property Language As String
    End Class

    Public Class Room
        Public Property Id As String
        Public Property Name As String
        Public Property Type As RoomType = RoomType.Conference
        Public Property Visibility As RoomVisibility = RoomVisibility.Public
        Public Property SourceLang As String = "auto"
        ''' <summary>"local" or "web" — mirrors the template's AudioSource so the web
        ''' client knows whether to offer the host a Broadcast-mic button.</summary>
        Public Property AudioSource As String = "local"
        ''' <summary>Web-mic capture hint: False = browser processing on (echo cancellation
        ''' etc., right for laptop/phone mics), True = raw (right for PA/soundboard feeds).</summary>
        Public Property WebMicRaw As Boolean = False
        ''' <summary>Local-capture rooms: the input device the room is capturing from right now
        ''' (resolved at room start / restart), shown in the host panel's audio-input picker.</summary>
        Public Property AudioDeviceName As String = ""
        ''' <summary>Local-capture rooms: the template's saved input when it was NOT found at the
        ''' last capture start (USB box unplugged, renamed) — the room fell back to the default
        ''' input and the host panel asks the host to choose. "" = the saved input was used.</summary>
        Public Property AudioDeviceMissing As String = ""
        Public Property MaxSegmentSec As Integer = 15
        Public Property VadSilenceMs As Integer = 800
        Public Property BeamSize As Integer = 7
        Public Property InitialPrompt As String = ""
        Public Property TemplateId As String = ""
        ''' <summary>
        ''' Translation engine key for this room ("" = the global default). Conference rooms
        ''' inherit it from their template; conversation rooms can pick one at creation. Lets
        ''' different rooms use different (incl. offline) translation engines concurrently.
        ''' </summary>
        Public Property TranslationBackendKey As String = ""
        ''' <summary>Active conference speaker (SpeakerProfile id; "" = the room template's own STT reference).</summary>
        Public Property ActiveSpeakerId As String = ""
        ''' <summary>Session connectivity mode ("online"/"offline") — gates which engines are eligible.</summary>
        Public Property Mode As String = "online"
        ''' <summary>Resolved Display template for this room (Nothing = app-global appearance, viewer defaults).</summary>
        Public Property Display As Global.EveryTongue.Models.Templates.DisplayTemplate
        Public Property CreatedAt As DateTime = DateTime.Now
        ''' <summary>Hours after CreatedAt at which the room closes itself (from the
        ''' conference template); 0 = never.</summary>
        Public Property AutoCloseHours As Integer = 0
        Public Property IsActive As Boolean = True
        Public Property HostClientId As String
        Public Property Config As New RoomConfig()

        ''' <summary>Clients who already submitted post-close feedback — one
        ''' submission per client; lives exactly as long as the Room object
        ''' (the ~1h post-close purge window in CleanupIdleRooms).</summary>
        Public ReadOnly Property FeedbackClientIds As New Concurrent.ConcurrentDictionary(Of String, Byte)

        ''' <summary>Secret token for host reconnection (GUID generated at creation).</summary>
        Public Property HostToken As String = ""

        ''' <summary>When locked, no new clients can join.</summary>
        Public Property IsLocked As Boolean = False

        ''' <summary>
        ''' Set of client IDs currently in this room.
        ''' Client state itself lives in SubtitleService._clients.
        ''' </summary>
        Public ReadOnly Property ClientIds As New ConcurrentDictionary(Of String, Byte)()

        ''' <summary>Virtual members on shared devices (host-managed).</summary>
        Public ReadOnly Property VirtualMembers As New ConcurrentDictionary(Of String, VirtualMember)()

        Public ReadOnly Property ClientCount As Integer
            Get
                Return ClientIds.Count
            End Get
        End Property

        ''' <summary>Timestamp of the last activity (client join/leave, message).</summary>
        Public Property LastActivityAt As DateTime = DateTime.Now

        Public Sub TouchActivity()
            LastActivityAt = DateTime.Now
        End Sub
    End Class

End Namespace
