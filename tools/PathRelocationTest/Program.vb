Imports System.IO
Imports EveryTongue.Models

' Tests ConfigManager.RelocatedPath - re-finding tool paths after the install folder moved
' (C:\Src -> D:\Src, 29 Nov 2026). Builds a fake app folder under the folder given as the
' first argument, then checks each case. Prints PASS/FAIL per case; exit code 0 = all pass.
'   dotnet run --project "D:\Src\EveryTongue\tools\PathRelocationTest" -- "D:\Src\_scratch\reloc"
Module Program
    Function Main(args As String()) As Integer
        If args.Length < 1 Then
            Console.WriteLine("usage: PathRelocationTest <empty work folder>")
            Return 2
        End If
        Dim baseDir = Path.Combine(args(0), "NewPlace", "EveryTongue", "bin", "Publish")
        Directory.CreateDirectory(Path.Combine(baseDir, "SubtitleEdit"))
        Directory.CreateDirectory(Path.Combine(baseDir, "whisper"))
        Directory.CreateDirectory(Path.Combine(baseDir, "faster-whisper-large-v3"))
        File.WriteAllText(Path.Combine(baseDir, "SubtitleEdit", "SubtitleEdit.exe"), "")
        File.WriteAllText(Path.Combine(baseDir, "whisper", "whisper-cli.exe"), "")
        File.WriteAllText(Path.Combine(baseDir, "ggml-silero-v6.2.0.bin"), "")
        baseDir &= Path.DirectorySeparatorChar   ' AppDomain.BaseDirectory ends with a separator

        ' old location: a drive that does not exist, so nothing there is found
        Dim oldBase = "Q:\OldPlace\EveryTongue\bin\Publish"
        Dim cases As (Name As String, Value As String, Expected As String)() = {
            ("moved file in a subfolder", oldBase & "\SubtitleEdit\SubtitleEdit.exe", ".\SubtitleEdit\SubtitleEdit.exe"),
            ("moved file, legacy whisper subfolder", oldBase & "\whisper\whisper-cli.exe", ".\whisper\whisper-cli.exe"),
            ("moved file in the app folder", oldBase & "\ggml-silero-v6.2.0.bin", ".\ggml-silero-v6.2.0.bin"),
            ("moved folder (model directory)", oldBase & "\faster-whisper-large-v3", ".\faster-whisper-large-v3"),
            ("the old app folder itself", oldBase, "."),
            ("the old app folder with a trailing slash", oldBase & "\", "."),
            ("file missing everywhere (left alone)", "Q:\Models\ggml-large-v3.bin", Nothing),
            ("still exists (left alone)", baseDir & "SubtitleEdit\SubtitleEdit.exe", Nothing),
            ("relative path (left alone)", ".\yt-dlp.exe", Nothing),
            ("empty (left alone)", "", Nothing),
            ("only the last folder name matches (no false '.')", "Q:\Other\Publish", Nothing)
        }
        Dim fails = 0
        For Each c In cases
            Dim got = ConfigManager.RelocatedPath(c.Value, baseDir)
            Dim ok = String.Equals(got, c.Expected, StringComparison.OrdinalIgnoreCase)
            If Not ok Then fails += 1
            Console.WriteLine($"{If(ok, "PASS", "FAIL")}  {c.Name,-48} got {If(got, "(unchanged)"),-34} expected {If(c.Expected, "(unchanged)")}")
        Next
        Console.WriteLine(If(fails = 0, $"ALL {cases.Length} CASES PASS", $"{fails} of {cases.Length} CASES FAILED"))
        Return If(fails = 0, 0, 1)
    End Function
End Module
