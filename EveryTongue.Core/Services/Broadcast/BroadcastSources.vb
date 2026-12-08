Imports System.Threading

Namespace Services.Broadcast

    ''' <summary>
    ''' A capture source for the audio broadcast: delivers MONO float samples at
    ''' 48 kHz, in blocks of any size, on its own thread. The sound-card source lives
    ''' in the Windows head (NAudio WASAPI) and reaches the core through
    ''' ServerOptions.BroadcastCaptureFactory — the same split as the TTS sink.
    ''' </summary>
    Public Interface IBroadcastCaptureSource
        Inherits IDisposable
        Sub Start(onSamples As Action(Of Single(), Integer))
        Sub [Stop]()
        ''' <summary>Raised when capture stops by itself (device removed, driver error).</summary>
        Event Failed As EventHandler(Of String)
    End Interface

    ''' <summary>
    ''' Test tone: 300 ms beeps at 1 kHz, once a second, at -18 dBFS. Lets the admin
    ''' check the phones and the Wi-Fi with no microphone. A steady tone that does not
    ''' grow, so the feedback guard leaves it alone.
    ''' </summary>
    Public Class TestToneSource
        Implements IBroadcastCaptureSource

        Private _thread As Thread
        Private _running As Boolean
        Private _onSamples As Action(Of Single(), Integer)

        Public Event Failed As EventHandler(Of String) Implements IBroadcastCaptureSource.Failed

        Public Sub Start(onSamples As Action(Of Single(), Integer)) Implements IBroadcastCaptureSource.Start
            If _running Then Return
            _onSamples = onSamples
            _running = True
            _thread = New Thread(AddressOf Run) With {.IsBackground = True, .Name = "BroadcastTestTone"}
            _thread.Start()
        End Sub

        Private Sub Run()
            Const Rate As Integer = SoundChain.InputRate
            Const Block As Integer = SoundChain.BlockSamples
            Dim amp = SoundChain.DbToGain(-18)
            Dim buf(Block - 1) As Single
            Dim n As Long = 0
            Dim sw = Diagnostics.Stopwatch.StartNew()
            Dim blocks As Long = 0
            While _running
                For i = 0 To Block - 1
                    Dim posInSecond = n Mod Rate
                    Dim beep = posInSecond < Rate * 3 \ 10
                    ' 5 ms ramps at both ends of each beep: no clicks.
                    Dim ramp = Math.Min(1.0, Math.Min(posInSecond, Rate * 3 \ 10 - posInSecond) / (Rate * 0.005))
                    buf(i) = If(beep, CSng(amp * ramp * Math.Sin(2 * Math.PI * 1000 * n / Rate)), 0.0F)
                    n += 1
                Next
                _onSamples?.Invoke(buf, Block)
                blocks += 1
                ' Pace on the wall clock: block k is due at k × 10 ms.
                Dim waitMs = blocks * 10 - sw.ElapsedMilliseconds
                If waitMs > 0 Then Thread.Sleep(CInt(waitMs))
            End While
        End Sub

        Public Sub [Stop]() Implements IBroadcastCaptureSource.Stop
            _running = False
            _thread?.Join(500)
            _thread = Nothing
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            [Stop]()
        End Sub
    End Class

End Namespace
