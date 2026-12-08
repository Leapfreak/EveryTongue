Imports NAudio.CoreAudioApi
Imports NAudio.Wave
Imports EveryTongue.Services.Broadcast

Namespace Services.Audio
    ''' <summary>
    ''' Sound-card source for the audio broadcast: WASAPI shared mode, event-driven,
    ''' 10 ms buffers (lowest delay; the STT live-server can read the same input at the
    ''' same time). Converts the device mix format (any rate, channels, float/PCM) to
    ''' mono float at 48 kHz. NDI Tools' "NDI Virtual Input" is captured the same way.
    ''' Reaches the core through ServerOptions.BroadcastCaptureFactory.
    ''' </summary>
    Public Class WasapiBroadcastCapture
        Implements IBroadcastCaptureSource

        ''' <summary>KSDATAFORMAT_SUBTYPE_IEEE_FLOAT (the usual shared-mode mix format).</summary>
        Private Shared ReadOnly IeeeFloatSubFormat As New Guid("00000003-0000-0010-8000-00aa00389b71")

        Private ReadOnly _device As MMDevice
        Private _capture As WasapiCapture
        Private _onSamples As Action(Of Single(), Integer)
        Private _stopping As Boolean
        ' Linear-interpolation resampler state (device rate → 48 kHz).
        Private _step As Double = 1
        Private _phase As Double
        Private _last As Single

        Public Event Failed As EventHandler(Of String) Implements IBroadcastCaptureSource.Failed

        ''' <summary>True = capture what this device PLAYS (loopback of an output).</summary>
        Private ReadOnly _loopback As Boolean

        Private Sub New(device As MMDevice, Optional loopback As Boolean = False)
            _device = device
            _loopback = loopback
        End Sub

        ''' <summary>What this computer plays: loopback of the Windows default output, or
        ''' Nothing when there is no output device. Windows sends no packets while
        ''' nothing plays; the phones then show "no sound is being sent".</summary>
        Public Shared Function CreateLoopback() As Services.Broadcast.IBroadcastCaptureSource
            Using en As New MMDeviceEnumerator()
                If Not en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) Then Return Nothing
                Return New WasapiBroadcastCapture(en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia), loopback:=True)
            End Using
        End Function

        ''' <summary>Active capture inputs by friendly name (the broadcast source picker).</summary>
        Public Shared Function GetInputNames() As List(Of String)
            Using en As New MMDeviceEnumerator()
                Return en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).
                    Select(Function(d) d.FriendlyName).
                    Distinct(StringComparer.OrdinalIgnoreCase).
                    OrderBy(Function(n) n, StringComparer.OrdinalIgnoreCase).ToList()
            End Using
        End Function

        ''' <summary>The input with this friendly name (trimmed, case-insensitive), or
        ''' Nothing when it is not plugged in. Empty name = the Windows default input.</summary>
        Public Shared Function Create(name As String) As WasapiBroadcastCapture
            Using en As New MMDeviceEnumerator()
                Dim wanted = If(name, "").Trim()
                If wanted.Length = 0 Then
                    ' No capture input at all: Windows answers "element not found" (0x80070490).
                    If Not en.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia) Then Return Nothing
                    Return New WasapiBroadcastCapture(en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
                End If
                Dim dev = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).
                    FirstOrDefault(Function(d) String.Equals(d.FriendlyName.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                Return If(dev Is Nothing, Nothing, New WasapiBroadcastCapture(dev))
            End Using
        End Function

        Public Sub Start(onSamples As Action(Of Single(), Integer)) Implements IBroadcastCaptureSource.Start
            _onSamples = onSamples
            _capture = If(_loopback, New WasapiLoopbackCapture(_device), New WasapiCapture(_device, True, 10))
            _step = _capture.WaveFormat.SampleRate / CDbl(SoundChain.InputRate)
            AddHandler _capture.DataAvailable, AddressOf OnData
            AddHandler _capture.RecordingStopped, AddressOf OnStopped
            Dim wf = _capture.WaveFormat
            Services.Infrastructure.AppLogger.Log(Services.Infrastructure.LogEvents.BCAST_CAPTURE_START,
                $"Audio broadcast: Windows {If(_loopback, "output (loopback)", "input")} '{_device.FriendlyName}' (id {_device.ID}) format {wf.SampleRate} Hz, {wf.Channels} ch, {wf.BitsPerSample}-bit {wf.Encoding}")
            _capture.StartRecording()
        End Sub

        Private Sub OnData(sender As Object, e As WaveInEventArgs)
            Dim fmt = _capture.WaveFormat
            Dim ch = fmt.Channels
            Dim bytesPerSample = fmt.BitsPerSample \ 8
            Dim frames = e.BytesRecorded \ (bytesPerSample * ch)
            ' WASAPI sometimes delivers an empty packet: nothing to do (mono(frames - 1) below would be mono(-1)).
            If frames <= 0 Then Return
            Dim ext = TryCast(fmt, WaveFormatExtensible)
            Dim isFloat = fmt.Encoding = WaveFormatEncoding.IeeeFloat OrElse
                (ext IsNot Nothing AndAlso ext.SubFormat = IeeeFloatSubFormat)
            Dim mono(frames - 1) As Single
            For f = 0 To frames - 1
                Dim sum = 0.0F
                For c = 0 To ch - 1
                    sum += ReadSample(e.Buffer, (f * ch + c) * bytesPerSample, bytesPerSample, isFloat)
                Next
                mono(f) = sum / ch
            Next
            If Math.Abs(_step - 1) < 0.000001 Then
                _onSamples?.Invoke(mono, frames)
                Return
            End If
            ' Resample: output sample k sits at input position _phase + k·step.
            Dim out As New List(Of Single)(CInt(frames / _step) + 2)
            While _phase < frames
                Dim i0 = CInt(Math.Floor(_phase))
                Dim frac = CSng(_phase - i0)
                Dim a = If(i0 = 0, _last, mono(i0 - 1))
                Dim b = mono(i0)
                ' Position p maps to samples (p-1, p): keeps one sample of history across blocks.
                out.Add(a + (b - a) * frac)
                _phase += _step
            End While
            _phase -= frames
            _last = mono(frames - 1)
            _onSamples?.Invoke(out.ToArray(), out.Count)
        End Sub

        Private Shared Function ReadSample(buf As Byte(), offset As Integer, bytes As Integer, isFloat As Boolean) As Single
            If isFloat Then Return BitConverter.ToSingle(buf, offset)
            Select Case bytes
                Case 2 : Return BitConverter.ToInt16(buf, offset) / 32768.0F
                Case 3 : Return ((CInt(buf(offset + 2)) << 24) Or (CInt(buf(offset + 1)) << 16) Or (CInt(buf(offset)) << 8)) / 2147483648.0F
                Case 4 : Return BitConverter.ToInt32(buf, offset) / 2147483648.0F
                Case Else : Return 0
            End Select
        End Function

        Private Sub OnStopped(sender As Object, e As StoppedEventArgs)
            If _stopping Then Return
            RaiseEvent Failed(Me, If(e.Exception?.Message, "the input stopped"))
        End Sub

        Public Sub [Stop]() Implements IBroadcastCaptureSource.Stop
            _stopping = True
            Try
                _capture?.StopRecording()
            Catch ex As Exception
                Services.Infrastructure.AppLogger.Log(Services.Infrastructure.LogEvents.BCAST_DEVICE_ERROR,
                    $"Audio broadcast: stopping the sound card failed: {ex.Message}")
            End Try
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            [Stop]()
            _capture?.Dispose()
            _capture = Nothing
            _device.Dispose()
        End Sub
    End Class
End Namespace
