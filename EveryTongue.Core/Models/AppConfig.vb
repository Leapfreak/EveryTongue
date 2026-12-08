Imports System.Text.Json.Serialization

Namespace Models

    <JsonConverter(GetType(JsonStringEnumConverter))>
    Public Enum ThemeMode
        System
        Light
        Dark
    End Enum

    <JsonConverter(GetType(JsonStringEnumConverter))>
    Public Enum LogVerbosity
        Minimal
        Normal
        Verbose
    End Enum

    ''' <summary>How system-wide dictation captures speech.</summary>
    <JsonConverter(GetType(JsonStringEnumConverter))>
    Public Enum DictationStyle
        ''' <summary>Toggle on = listen continuously, inject each committed utterance.</summary>
        Continuous
        ''' <summary>Hold the PTT hotkey to capture; inject only while held.</summary>
        PushToTalk
    End Enum

    ''' <summary>How dictated text is inserted into the focused control.</summary>
    <JsonConverter(GetType(JsonStringEnumConverter))>
    Public Enum DictationInsertMode
        ''' <summary>Synthesized Unicode keystrokes (no clipboard impact).</summary>
        SendInput
        ''' <summary>Clipboard + Ctrl+V (prior clipboard restored).</summary>
        ClipboardPaste
    End Enum

    ''' <summary>
    ''' English-pivot routing for weak language pairs (e.g. cat→swe): translate
    ''' source→English→target instead of direct when the pair is not well served.
    ''' </summary>
    <JsonConverter(GetType(JsonStringEnumConverter))>
    Public Enum TranslationPivotMode
        ''' <summary>Always translate direct (pre-pivot behaviour).</summary>
        Off
        ''' <summary>Pivot per the direct-pairs data file + each engine's English-centric bias.</summary>
        Auto
        ''' <summary>Pivot every non-English pair regardless of the data file.</summary>
        Always
    End Enum

    Public Class AppConfig

#Region "Paths & Tools"

        Public Property PathWhisper As String = ".\whisper-cli.exe"

        Public Property PathYtdlp As String = ".\yt-dlp.exe"

        Public Property PathFfmpeg As String = ".\ffmpeg.exe"

        Public Property PathFfprobe As String = ".\ffprobe.exe"

        Public Property PathModel As String = ".\ggml-large-v3.bin"

        Public Property PathModelAudio As String = ".\ggml-large-v3.bin"

        Public Property PathSubtitleEdit As String = ".\SubtitleEdit\SubtitleEdit.exe"

        Public Property PathOutputRoot As String = "."

        ''' <summary>Path to whisper-server.exe (Vulkan build) for whisper-cpp backends.</summary>
        Public Property PathWhisperServer As String = ".\whisper-server.exe"

        ''' <summary>Path to GGML model file for whisper-cpp backends.</summary>
        Public Property PathWhisperCppModel As String = ".\ggml-large-v3.bin"

        ''' <summary>One-time-flip marker: pre-2.11.2 configs defaulted the live GGML
        ''' model to large-v3-turbo. ConfigManager.ApplyDefaults upgrades them to full
        ''' large-v3 once (only when that file exists) and sets this flag so a user
        ''' who deliberately picks turbo again afterwards is never re-flipped.</summary>
        <JsonIgnore(Condition:=JsonIgnoreCondition.WhenWritingDefault)>
        Public Property LiveGgmlTurboDefaultMigrated As Boolean = False

        ''' <summary>Path to CTranslate2 model directory for faster-whisper backend.</summary>
        Public Property PathFasterWhisperModel As String = ".\faster-whisper-large-v3"

        ''' <summary>Path to Silero VAD GGML model for whisper-server built-in VAD.</summary>
        Public Property PathSileroVadModel As String = ".\ggml-silero-v6.2.0.bin"

        Public Property YtdlpFormat As String = "bestvideo[ext=mp4]+bestaudio[ext=m4a]/best[ext=mp4]"

#End Region

#Region "UI & Shell"

        Public Property UiLanguage As String = "en"

        Public Property Theme As ThemeMode = ThemeMode.Light

        Public Property MinimizeToTray As Boolean = True

        Public Property StartMinimized As Boolean = False

        Public Property StartWithWindows As Boolean = False

        Public Property AllowFirewall As Boolean = True

        Public Property FirstRunComplete As Boolean = False

#End Region

#Region "Logging"

        Public Property LogLevel As LogVerbosity = LogVerbosity.Normal

        Public Property LogsDirectory As String = ".\logs"

        Public Property LogPanelHeight As Integer = 250

        Public Property LogRouting As Services.Infrastructure.LogRoutingConfig

#End Region

#Region "Batch transcription (whisper-cli)"

        Public Property ParallelJobs As Integer = 4

        Public Property ChunkSizeSec As Integer = 300

        Public Property PollIntervalMs As Integer = 2000

        Public Property ChunkTimeoutMin As Integer = 60

        Public Property KeepChunkFiles As Boolean = False

        Public Property KeepPreview As Boolean = True

        Public Property OutputSrt As Boolean = True

        Public Property OutputVtt As Boolean = False

        Public Property OutputTxt As Boolean = False

        Public Property OutputJson As Boolean = False

        Public Property OutputCsv As Boolean = False

        Public Property OutputLrc As Boolean = False

        Public Property Language As String = "auto"

        Public Property OutputLanguage As String = "en"

        Public Property Threads As Integer = 4

        Public Property Processors As Integer = 1

        Public Property BeamSize As Integer = 5

        Public Property BestOf As Integer = 1

        Public Property Temperature As Single = 0.0F

        Public Property TemperatureInc As Single = 0.2F

        Public Property MaxContext As Integer = 0

        Public Property WordThreshold As Single = 0.01F

        Public Property EntropyThreshold As Single = 2.4F

        Public Property LogProbThreshold As Single = -1.0F

        Public Property NoSpeechThreshold As Single = 0.6F

        Public Property SplitOnWord As Boolean = True

        Public Property NoGpu As Boolean = False

        Public Property FlashAttn As Boolean = False

        Public Property PrintProgress As Boolean = False

        Public Property PrintColours As Boolean = False

        Public Property Diarize As Boolean = False

        Public Property Tinydiarize As Boolean = False

        Public Property NoTimestamps As Boolean = False

        Public Property MaxSegmentLength As Integer = 0

        Public Property MaxTokens As Integer = 0

        Public Property AudioContext As Integer = 0

        Public Property InitialPrompt As String = ""

        Public Property TranslateToEnglish As Boolean = False

        Public Property VadThreshold As Single = 0.6F

#End Region

#Region "Live STT (engine selection & session)"

        Public Property SttBackend As String = "whisper-cpp-vulkan"

        ''' <summary>
        ''' API keys for online STT engines, keyed by backend key (e.g.
        ''' "google-cloud-stt", "speechmatics"). Each engine keeps its own key so
        ''' switching engines doesn't clobber another's credential.
        ''' </summary>
        Public Property SttApiKeys As New Dictionary(Of String, String)

        ''' <summary>Resolve the API key for an STT backend from the per-engine store.</summary>
        Public Function GetSttApiKey(backendKey As String) As String
            If backendKey Is Nothing Then Return ""
            Dim value As String = Nothing
            If SttApiKeys IsNot Nothing AndAlso SttApiKeys.TryGetValue(backendKey, value) AndAlso Not String.IsNullOrEmpty(value) Then
                Return value
            End If
            Return ""
        End Function

        ''' <summary>Store the API key for an STT backend.</summary>
        Public Sub SetSttApiKey(backendKey As String, value As String)
            If String.IsNullOrEmpty(backendKey) Then Return
            If SttApiKeys Is Nothing Then SttApiKeys = New Dictionary(Of String, String)
            SttApiKeys(backendKey) = If(value, "")
        End Sub

        ''' <summary>
        ''' Legacy single Google STT key — deserialize-only. Read from pre-1.8.x
        ''' configs and migrated once into SttApiKeys by ConfigManager.ApplyDefaults,
        ''' which then clears it to Nothing so it is never written back out.
        ''' </summary>
        <JsonIgnore(Condition:=JsonIgnoreCondition.WhenWritingDefault)>
        Public Property GoogleCloudSttApiKey As String = Nothing

        Public Property LastLiveDeviceId As String = ""

        Public Property LiveServerPort As Integer = 5091

        Public Property LiveComputeType As String = "int8_float16"

        Public Property LiveVadSilenceMs As Integer = 300

        Public Property LiveMaxSegmentSec As Integer = 30

        Public Property LiveInterimIntervalMs As Integer = 1000

        ''' <summary>Port for whisper-server.exe inference endpoint.</summary>
        Public Property WhisperServerPort As Integer = 8178

        ''' <summary>Give WHISPER rooms the Speechmatics clause treatment: guillotined chunks (cut without a pause) are glued, then SaT re-splits into proper sentences at a real pause before translation. MEASURED 2026-07-29 (tools/whisper_sat_ab.py, real sermon): without it 1.35× over-fragmented vs batch (the 15s max-segment cut slices mid-sentence during continuous speech); with it 0.96 = batch parity. Default ON (user decision 2026-07-29); degrades gracefully to punctuation splitting when the SaT model isn't installed.</summary>
        Public Property WhisperUseSatHold As Boolean = True

        ''' <summary>EOU auto-tune for WHISPER rooms: the VAD state machine measures the speaker's resumed pauses (silence runs that ended with speech coming back) and retunes the soft/hard commit thresholds in place — fast readers commit sooner, slow deliberate pausers don't get ripped mid-thought. Whisper twin of SpeechmaticsAutoTuneEou; the tuning policy (p85 → bucket, hysteresis, cooldown) is shared via live-server/pace_tuner.py. Default ON (user decision 2026-07-29: "vastly different styles of speakers").</summary>
        Public Property WhisperAutoTuneEou As Boolean = True

#End Region

#Region "Speechmatics"

        ''' <summary>Speechmatics real-time region: "eu2" (default) or "us".</summary>
        Public Property SpeechmaticsRegion As String = "eu2"

        ''' <summary>Speechmatics operating point: "enhanced" (best accuracy) or "standard" (lower latency).</summary>
        Public Property SpeechmaticsOperatingPoint As String = "enhanced"

        ''' <summary>
        ''' Speechmatics end-of-utterance silence trigger (ms): how long a pause before
        ''' Speechmatics declares an utterance finished and emits a commit. The root
        ''' control for fragmentation — raise it for pause-heavy speakers so
        ''' Speechmatics stops splitting mid-sentence. Default 1000: a two-speaker audio A/B
        ''' proved NO single value serves both — a slow pauser wants ~1.4s (halves mid-phrase
        ''' fragmentation) but a FAST reader balloons/collapses above ~1.0s (giant run-on
        ''' commits, even text loss at 1.4s). 1000 is the best fixed compromise (full
        ''' slow-speaker benefit, fast speakers chunky-but-not-broken). The failure modes are
        ''' asymmetric — too-high is catastrophic for fast speakers, too-low only mildly
        ''' fragments slow ones — so err toward this moderate value + per-speaker override.
        ''' The real fix is EOU auto-adjust by detected pace (see PLAN.md).
        ''' </summary>
        Public Property SpeechmaticsEouSilenceMs As Integer = 1000

        ''' <summary>Speechmatics real-time max_delay (ms): how long the engine waits before
        ''' finalizing a segment. Higher = more lookahead → fuller, better-punctuated, more
        ''' accurate finals (live partials still stream in real-time; only the committed text
        ''' lags). Default 2000 (was hardcoded 1000); doesn't affect fragmentation, only
        ''' accuracy/fullness vs latency. 0 = engine default.</summary>
        Public Property SpeechmaticsMaxDelayMs As Integer = 2000

        ''' <summary>When True (default), the live-server continuously measures the speaker's
        ''' pace (inter-word pauses) and auto-adjusts the EOU silence trigger per speaker —
        ''' high for slow pausers, low for fast readers — reconnecting the session on a change.
        ''' SpeechmaticsEouSilenceMs becomes the starting baseline. False = fixed EOU.</summary>
        Public Property SpeechmaticsAutoTuneEou As Boolean = True

        ' Speechmatics-only. When on, the conference pipeline holds each
        ' END_OF_UTTERANCE fragment and merges consecutive fragments into one
        ' clause before translating, so pause-heavy speakers don't get their
        ' sentences chopped into separately-translated pieces. Every threshold
        ' below is a live-tunable dial (read fresh on each evaluation — changes
        ' apply without restarting a room). All gated behind the master switch
        ' AND backend == "speechmatics"; other STT pipelines are never affected.
        ''' <summary>Master switch for Speechmatics clause hold-and-lock. Default OFF (zero behaviour change).</summary>
        Public Property SpeechmaticsHoldClauses As Boolean = False

        ''' <summary>Silence (ms) after the last fragment before an accumulated clause is locked and broadcast. Default 1400: Phase 0 log analysis found natural mid-thought pauses reach ~p95=1400ms, so 1200 was locking slightly early.</summary>
        Public Property SpeechmaticsClauseGraceMs As Integer = 1400

        ''' <summary>Hard cap (ms): lock a clause once it is this old, regardless of pauses (runaway guard).</summary>
        Public Property SpeechmaticsClauseMaxMs As Integer = 8000

        ''' <summary>Hard cap (chars): lock a clause once it reaches this length (runaway guard).</summary>
        Public Property SpeechmaticsClauseMaxChars As Integer = 300

        ''' <summary>How often (ms) the conference controller polls accumulators for grace-window expiry.</summary>
        Public Property SpeechmaticsClauseTimerMs As Integer = 300

        ''' <summary>Use SaT (wtpsplit) to re-segment each held clause into proper sentences at the pause — engine-agnostic, list-free (replaces the function-word merge). Requires HoldClauses on. Needs the SaT lib+model available to live-server.</summary>
        Public Property SpeechmaticsUseSat As Boolean = False

        ''' <summary>SaT split threshold ×100 (e.g. 10 = 0.10). Lower = more merges (recovers more cuts, risks over-merge); higher = more splits.</summary>
        Public Property SpeechmaticsSatThresholdPercent As Integer = 10

        ''' <summary>SaT model name (wtpsplit): sat-3l-sm (default) or sat-12l-sm (heavier, more accurate).</summary>
        Public Property SpeechmaticsSatModel As String = "sat-3l-sm"

        ''' <summary>Feed biblical proper nouns to Speechmatics as additional_vocab (auto-selected by session language). DEFAULT OFF (2026-07-09): the whole-Bible list misfires (rare names like "Haixum" replacing common words) with no proven benefit — opt in only after a proper A/B, and prefer the book-scoped redesign.</summary>
        Public Property SpeechmaticsBiblicalVocab As Boolean = False

#End Region

#Region "Service vocab"

        ''' <summary>Session-lifetime people names fed to STT engines as the service_vocab layer (speakers, sermon-notes nouns). Survives book and language changes; edited via Tools → Service Names. PROVEN lever 2026-07-26: Joni 0/9 → 9/9 on real service audio.</summary>
        Public Property ServiceNames As New List(Of ServiceNameEntry)

#End Region

#Region "Translation"

        Public Property TranslationBackend As String = "nllb"

        Public Property TranslationEnabled As Boolean = True

        ''' <summary>English-pivot routing mode for weak pairs (Off/Auto/Always). See TranslationPivotMode.</summary>
        Public Property TranslationPivotMode As TranslationPivotMode = TranslationPivotMode.Auto

        ''' <summary>
        ''' FLORES code of the pivot language (default English). No UI — engines are
        ''' English-centric today; edit the config file if that ever changes.
        ''' </summary>
        Public Property TranslationPivotLanguage As String = "eng_Latn"

        ''' <summary>
        ''' API keys for online translation engines, keyed by backend key (e.g.
        ''' "google-translate", "deepl"). Each engine keeps its own key so
        ''' switching engines doesn't clobber another's credential.
        ''' </summary>
        Public Property TranslationApiKeys As New Dictionary(Of String, String)

        ''' <summary>Resolve the API key for a translation backend from the per-engine store.</summary>
        Public Function GetTranslationApiKey(backendKey As String) As String
            If backendKey Is Nothing Then Return ""
            Dim value As String = Nothing
            If TranslationApiKeys IsNot Nothing AndAlso TranslationApiKeys.TryGetValue(backendKey, value) AndAlso Not String.IsNullOrEmpty(value) Then
                Return value
            End If
            Return ""
        End Function

        ''' <summary>Store the API key for a translation backend.</summary>
        Public Sub SetTranslationApiKey(backendKey As String, value As String)
            If String.IsNullOrEmpty(backendKey) Then Return
            If TranslationApiKeys Is Nothing Then TranslationApiKeys = New Dictionary(Of String, String)
            TranslationApiKeys(backendKey) = If(value, "")
        End Sub

        ''' <summary>
        ''' Endpoints (URL, or region name for engines that use regions) for online
        ''' translation engines, keyed by backend key (e.g. "libretranslate",
        ''' "amazon-translate"). Empty/absent = use the registry entry's
        ''' DefaultEndpoint. Mirrors the TranslationApiKeys per-engine pattern.
        ''' </summary>
        Public Property TranslationEndpoints As New Dictionary(Of String, String)

        ''' <summary>Resolve the endpoint for a translation backend from the per-engine store ("" when unset).</summary>
        Public Function GetTranslationEndpoint(backendKey As String) As String
            If backendKey Is Nothing Then Return ""
            Dim value As String = Nothing
            If TranslationEndpoints IsNot Nothing AndAlso TranslationEndpoints.TryGetValue(backendKey, value) AndAlso Not String.IsNullOrEmpty(value) Then
                Return value
            End If
            Return ""
        End Function

        ''' <summary>Store the endpoint for a translation backend.</summary>
        Public Sub SetTranslationEndpoint(backendKey As String, value As String)
            If String.IsNullOrEmpty(backendKey) Then Return
            If TranslationEndpoints Is Nothing Then TranslationEndpoints = New Dictionary(Of String, String)
            TranslationEndpoints(backendKey) = If(value, "")
        End Sub

        ''' <summary>
        ''' Monthly character budgets for cloud translation engines, keyed by
        ''' backend key (e.g. "deepl"). 0 or absent = no budget. Crossing a budget
        ''' logs ONE warning per backend per month — translation is never blocked.
        ''' </summary>
        Public Property TranslationMonthlyCharBudgets As New Dictionary(Of String, Long)

        ''' <summary>Resolve the monthly character budget for a translation backend (0 = no budget).</summary>
        Public Function GetTranslationCharBudget(backendKey As String) As Long
            If String.IsNullOrEmpty(backendKey) Then Return 0
            Dim value As Long
            If TranslationMonthlyCharBudgets IsNot Nothing AndAlso
               TranslationMonthlyCharBudgets.TryGetValue(backendKey, value) Then
                Return Math.Max(0L, value)
            End If
            Return 0
        End Function

        ''' <summary>Store the monthly character budget for a translation backend (0 = no budget).</summary>
        Public Sub SetTranslationCharBudget(backendKey As String, value As Long)
            If String.IsNullOrEmpty(backendKey) Then Return
            If TranslationMonthlyCharBudgets Is Nothing Then TranslationMonthlyCharBudgets = New Dictionary(Of String, Long)
            TranslationMonthlyCharBudgets(backendKey) = Math.Max(0L, value)
        End Sub

        ''' <summary>Master switch for log-only second-opinion translations (TRANS_SHADOW 4012).</summary>
        Public Property ShadowTranslationsEnabled As Boolean = True

        ''' <summary>Comma-separated CLOUD translation engine keys (e.g. "google-translate,deepl") that give LOG-ONLY second/third-opinion translations of every conference commit, so engines can be compared on real service data post-session (TRANS_SHADOW 4012). Never broadcast; raw engine output (no glossary) for a fair comparison. Engines without a key are skipped silently. Cloud engines cost per character. NOTE: Speechmatics can't be a shadow — it has no standalone text-translation API, and its inline translations are per-fragment (not comparable to whole-clause output).</summary>
        Public Property ShadowTranslationEngines As String = "google-translate"

        Public Property TranslationPort As Integer = 5090

        Public Property TranslationModelPath As String = ".\nllb-model"

        Public Property TranslationModelType As String = "nllb"

        Public Property TranslationDevice As String = "cuda"

        Public Property TranslationGlossaryPath As String = ".\translate-server\glossary.json"

        Public Property TranslationConcurrency As Integer = 3

        ''' <summary>Master switch: per-room rolling window of recent committed source
        ''' sentences, passed to context-capable engines (registry SupportsContext —
        ''' DeepL today, LLM engines later; NLLB/Google can't use it and never see it).
        ''' Log marker "ctx=Ns/Mch" on TRANS_RESULT/TRANS_SHADOW lines.</summary>
        Public Property TranslationContextEnabled As Boolean = True

        ''' <summary>Max recent sentences kept in a room's context window.</summary>
        Public Property TranslationContextSentences As Integer = 4

        ''' <summary>Max total characters of context sent per request (oldest sentences dropped first).</summary>
        Public Property TranslationContextMaxChars As Integer = 700

        ''' <summary>Sentences older than this leave the context window (a long silence
        ''' means the old context is probably a different topic).</summary>
        Public Property TranslationContextMaxAgeMinutes As Integer = 5

        ''' <summary>Terminology channel: entries from TranslationTerminologyPath that
        ''' match the current sentence are enforced by capable engines (DeepL
        ''' custom_instructions — may engage DeepL's slower quality model; disable if
        ''' live latency rises).</summary>
        Public Property TranslationTerminologyEnabled As Boolean = True

        Public Property TranslationTerminologyPath As String = ".\translate-server\terminology.json"

        ''' <summary>GGUF model FILE (not directory) for the SalamandraTA offline LLM
        ''' engine (llama-server). Delivered by the Download Manager.</summary>
        Public Property SalamandraModelPath As String = ".\salamandra-model\salamandraTA_7B_inst_q4.gguf"

        ''' <summary>Loopback port for the llama-server process backing SalamandraTA.</summary>
        Public Property SalamandraPort As Integer = 5097

        ''' <summary>Layers offloaded to GPU (llama-server -ngl). 99 = all (llama clamps
        ''' to the model's depth). 0 forces CPU.</summary>
        Public Property SalamandraGpuLayers As Integer = 99

        ''' <summary>llama-server context window in tokens (-c). 4096 comfortably holds
        ''' the rolling context window + prompt scaffolding.</summary>
        Public Property SalamandraContextTokens As Integer = 4096

        ''' <summary>How many LOCAL STT model processes may be resident at once
        ''' (registry-flagged local engines only; cloud engines bypass). Two rooms
        ''' sharing one model count as 1. Raise on GPUs with headroom.</summary>
        Public Property MaxConcurrentSttEngines As Integer = 1

        ''' <summary>How many LOCAL translation model processes may be resident at
        ''' once (NLLB sidecars, llama-server). Cloud/inline engines bypass.</summary>
        Public Property MaxConcurrentTranslationEngines As Integer = 1

        ''' <summary>How many LOCAL TTS model processes may be resident at once.
        ''' Reserved — binds when a heavy local TTS engine lands.</summary>
        Public Property MaxConcurrentTtsEngines As Integer = 1

        ''' <summary>The ONLY give-up rule for engine/sidecar loads: seconds of NO
        ''' progress (process alive but its log silent and the health probe failing)
        ''' before the load is declared failed. There is deliberately no absolute
        ''' cap — an engine that is visibly still loading keeps its slot however
        ''' slow the machine is; a dead process fails immediately.</summary>
        Public Property EngineLoadIdleTimeoutSeconds As Integer = 15

        ''' <summary>Port for the CometKiwi quality-estimation sidecar (benchmark only).</summary>
        Public Property QeServerPort As Integer = 5096

        ''' <summary>
        ''' HuggingFace access token — required once by the Download Manager to
        ''' fetch the license-gated CometKiwi model (free account; accept the
        ''' model license on its HF page first). Not needed at scoring time.
        ''' </summary>
        Public Property HuggingFaceToken As String = ""

#End Region

#Region "TTS"

        ''' <summary>
        ''' Comma-separated list of preferred TTS backends in priority order.
        ''' Values are TtsBackendRegistry keys (e.g. piper, mms-tts, edgetts,
        ''' azure-tts, google-tts, openai-tts). Empty = all (default fallback order).
        ''' </summary>
        Public Property TtsBackends As String = ""

        Public Property TtsConcurrency As Integer = 3

        ''' <summary>
        ''' API keys for online TTS engines, keyed by backend key (e.g.
        ''' "azure-tts", "google-tts", "openai-tts"). Each engine keeps its own
        ''' key so switching engines doesn't clobber another's credential.
        ''' Mirrors the TranslationApiKeys per-engine pattern.
        ''' </summary>
        Public Property TtsApiKeys As New Dictionary(Of String, String)

        ''' <summary>Resolve the API key for a TTS backend from the per-engine store.</summary>
        Public Function GetTtsApiKey(backendKey As String) As String
            If backendKey Is Nothing Then Return ""
            Dim value As String = Nothing
            If TtsApiKeys IsNot Nothing AndAlso TtsApiKeys.TryGetValue(backendKey, value) AndAlso Not String.IsNullOrEmpty(value) Then
                Return value
            End If
            Return ""
        End Function

        ''' <summary>Store the API key for a TTS backend.</summary>
        Public Sub SetTtsApiKey(backendKey As String, value As String)
            If String.IsNullOrEmpty(backendKey) Then Return
            If TtsApiKeys Is Nothing Then TtsApiKeys = New Dictionary(Of String, String)
            TtsApiKeys(backendKey) = If(value, "")
        End Sub

        ''' <summary>
        ''' Endpoints (URL, or region name for engines that use regions) for
        ''' online TTS engines, keyed by backend key (e.g. "azure-tts" stores
        ''' the Azure Speech region). Empty/absent = use the registry entry's
        ''' DefaultEndpoint. Mirrors the TranslationEndpoints per-engine pattern.
        ''' </summary>
        Public Property TtsEndpoints As New Dictionary(Of String, String)

        ''' <summary>Resolve the endpoint for a TTS backend from the per-engine store ("" when unset).</summary>
        Public Function GetTtsEndpoint(backendKey As String) As String
            If backendKey Is Nothing Then Return ""
            Dim value As String = Nothing
            If TtsEndpoints IsNot Nothing AndAlso TtsEndpoints.TryGetValue(backendKey, value) AndAlso Not String.IsNullOrEmpty(value) Then
                Return value
            End If
            Return ""
        End Function

        ''' <summary>Store the endpoint for a TTS backend.</summary>
        Public Sub SetTtsEndpoint(backendKey As String, value As String)
            If String.IsNullOrEmpty(backendKey) Then Return
            If TtsEndpoints Is Nothing Then TtsEndpoints = New Dictionary(Of String, String)
            TtsEndpoints(backendKey) = If(value, "")
        End Sub

#End Region

#Region "Subtitle server & rooms"

        Public Property SubtitleServerPort As Integer = 5080

        Public Property SubtitleBgColor As String = "#000000"

        Public Property SubtitleFgColor As String = "#FFFFFF"

        Public Property SubtitleFontFamily As String = "Segoe UI"

        Public Property SubtitleFontSize As Single = 14

        Public Property SubtitleFontBold As Boolean = True

        Public Property AdminPin As String = "1234"

        ''' <summary>HTTPS certificate for the subtitle server. Empty = the built-in
        ''' self-signed certificate (browsers warn). Set to a certificate for a real
        ''' domain name (e.g. from Let's Encrypt) and phones connect without
        ''' warnings. A .pem/.crt file (certificate + chain) needs
        ''' HttpsCertificateKeyPath; a .pfx file may need HttpsCertificatePassword.
        ''' The file is re-read when it changes, so certificate renewals need no
        ''' restart.</summary>
        Public Property HttpsCertificatePath As String = ""

        ''' <summary>Private key (.pem) for a .pem/.crt HttpsCertificatePath.</summary>
        Public Property HttpsCertificateKeyPath As String = ""

        ''' <summary>Password of a .pfx HttpsCertificatePath (empty = none).</summary>
        Public Property HttpsCertificatePassword As String = ""

        ''' <summary>Host name phones use in links and QR codes (e.g.
        ''' everytongue.example.org). Empty = the first host name in the custom
        ''' certificate, or the PC's LAN IP address when there is none.</summary>
        Public Property PublicHostName As String = ""

        ''' <summary>Also serve HTTPS on the standard port 443, so the phone address
        ''' needs no port number (https://local.example.org instead of
        ''' https://local.example.org:5081). The usual HTTPS port keeps working. If
        ''' another program already uses 443 the server starts without it (logged).</summary>
        Public Property HttpsStandardPort As Boolean = False

        ''' <summary>Lobby tier gate: when set, creating conversation/dictation rooms from the
        ''' web lobby requires this code ("Host tools"). Empty = open creation (legacy behaviour).
        ''' Lower-privilege than AdminPin — safe to hand to volunteers.</summary>
        Public Property CreatorCode As String = ""

        Public Property ConferenceTemplates As List(Of ConferenceTemplate) = New List(Of ConferenceTemplate)()

        ''' <summary>Audio broadcast for listeners (/listen): source + sound-chain presets.
        ''' Changed from the admin page (Audio broadcast card).</summary>
        Public Property AudioBroadcast As AudioBroadcastConfig = New AudioBroadcastConfig()

#End Region

#Region "Dictation"

        ''' <summary>Enable the system-wide dictation feature (tray toggle + hotkeys).</summary>
        Public Property DictationEnabled As Boolean = True

        Public Property DictationStyle As DictationStyle = DictationStyle.Continuous

        Public Property DictationInsertMode As DictationInsertMode = DictationInsertMode.SendInput

        ''' <summary>Toggle hotkey, e.g. "Control+Alt+D".</summary>
        Public Property DictationToggleHotkey As String = "Control+Alt+D"

        ''' <summary>Push-to-talk key, e.g. "F8" (held to talk).</summary>
        Public Property DictationPttHotkey As String = "F8"

        ''' <summary>Curated target languages (FLORES codes) shown in the tray output-language submenu.</summary>
        Public Property DictationTargetLanguages As New List(Of String)

        ''' <summary>Currently selected output language (FLORES code); "" = None / transcribe only.</summary>
        Public Property DictationActiveTargetLanguage As String = ""

        ''' <summary>STT input language ("auto" or a whisper code); used for capture + as translate source fallback.</summary>
        Public Property DictationSourceLanguage As String = "auto"

        ''' <summary>Audio input device index for dictation (0 = default input device). Legacy fallback — prefer DictationDeviceName.</summary>
        Public Property DictationDeviceIndex As Integer = 0

        ''' <summary>Dictation microphone by NAME (survives device-index drift, like ConferenceTemplate.AudioDeviceName). Empty = follow the Live workspace's last device.</summary>
        Public Property DictationDeviceName As String = ""

#End Region

#Region "Bible"

        Public Property BiblesDirectory As String = ".\Bibles"

        Public Property ShowBibleCopyright As Boolean = True

#End Region

#Region "Factory & path helpers"

        Public Shared Function CreateDefault() As AppConfig
            Return New AppConfig()
        End Function

        Public Shared Function ResolvePath(configPath As String) As String
            If String.IsNullOrWhiteSpace(configPath) Then Return ""
            If IO.Path.IsPathRooted(configPath) Then Return IO.Path.GetFullPath(configPath)
            Return IO.Path.GetFullPath(IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, configPath))
        End Function

#End Region

    End Class
End Namespace
