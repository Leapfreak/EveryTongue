Imports System.Threading
Imports EveryTongue.Services.Audio

' Sound-card source of the audio broadcast, on this PC's real inputs: lists the
' WASAPI capture inputs, then captures 2 s from each one (and from the Windows
' default) and checks the delivered sample count — 96,000 mono samples at 48 kHz
' whatever the device rate — and reports the level. A missing name must give Nothing.
' Silence is fine (no microphone plugged in); the sample count is what is checked.
'   dotnet run --project "C:\Users\Jeremy\Desktop\Source\EveryTongue\tools\WasapiCaptureTest"
Module Program
    Private _fails As Integer

    Function Main() As Integer
        Dim names = WasapiBroadcastCapture.GetInputNames()
        Console.WriteLine($"{names.Count} capture input(s): {String.Join(" | ", names)}")
        Check("an input that does not exist gives Nothing", WasapiBroadcastCapture.Create("No such input 12345") Is Nothing, "Create returned Nothing")
        If names.Count = 0 Then
            Check("no inputs: the Windows default gives Nothing (not an exception)", WasapiBroadcastCapture.Create("") Is Nothing, "Create("""") returned Nothing")
            Console.WriteLine("SKIP  capture — this PC has no capture input; run this test on a PC with a sound-card input")
        Else
            For Each name In New List(Of String) From {""}.Concat(names)
                CaptureTwoSeconds(name)
            Next
        End If
        Console.WriteLine()
        Console.WriteLine(If(_fails = 0, "ALL PASS", $"{_fails} FAILED"))
        Return If(_fails = 0, 0, 1)
    End Function

    Private Sub CaptureTwoSeconds(name As String)
        Dim label = If(name = "", "(Windows default input)", name)
        Dim cap As WasapiBroadcastCapture
        Try
            cap = WasapiBroadcastCapture.Create(name)
        Catch ex As Exception
            Check($"open {label}", False, ex.Message)
            Return
        End Try
        If cap Is Nothing Then
            Check($"open {label}", False, "not found")
            Return
        End If
        Dim total As Long = 0
        Dim peak = 0.0F
        Dim failed As String = Nothing
        AddHandler cap.Failed, Sub(s, reason) failed = reason
        Try
            cap.Start(Sub(buf, count)
                          Interlocked.Add(total, count)
                          For i = 0 To count - 1
                              peak = Math.Max(peak, Math.Abs(buf(i)))
                          Next
                      End Sub)
            Thread.Sleep(2000)
            cap.Stop()
        Catch ex As Exception
            failed = ex.Message
        Finally
            cap.Dispose()
        End Try
        Dim peakDb = If(peak <= 0, "silence", $"{20 * Math.Log10(peak):0.0} dBFS")
        ' 2 s at 48 kHz = 96,000; allow for start-up and the last partial buffer.
        Check($"capture {label}", failed Is Nothing AndAlso total > 90000 AndAlso total < 100000,
              If(failed, $"{total} samples in 2 s (96000 expected), peak {peakDb}"))
    End Sub

    Private Sub Check(name As String, ok As Boolean, detail As String)
        Console.WriteLine($"{If(ok, "PASS", "FAIL")}  {name} — {detail}")
        If Not ok Then _fails += 1
    End Sub
End Module
