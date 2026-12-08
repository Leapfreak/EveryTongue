Imports System.Threading
Imports EveryTongue.Models
Imports EveryTongue.Server
Imports EveryTongue.Services.Broadcast

' Audio broadcast tests with SYNTHETIC signals only (AUDIO_BROADCAST_PLAN.md "Testing"):
' filter responses, gate / compressor curves, the limiter never exceeds its ceiling,
' the feedback guard fires on a growing tone and NOT on speech, music or the test tone,
' decimation, and the fan-out (a slow listener does not affect another listener).
' Each case prints PASS/FAIL; exit code 0 = all pass.
'   dotnet run --project "C:\Users\Jeremy\Desktop\Source\EveryTongue\tools\BroadcastChainTest"
Module Program
    Private Const Fs As Integer = 48000
    Private _fails As Integer
    Private ReadOnly _rng As New Random(12345)

    Function Main(args As String()) As Integer
        Filters()
        Gate()
        CompressorCurve()
        LimiterCeiling()
        FeedbackGuardCases()
        DecimatorCases()
        ChainIntegrity()
        FanOut().GetAwaiter().GetResult()
        Console.WriteLine()
        Console.WriteLine(If(_fails = 0, "ALL PASS", $"{_fails} FAILED"))
        Return If(_fails = 0, 0, 1)
    End Function

    Private Sub Check(name As String, ok As Boolean, detail As String)
        Console.WriteLine($"{If(ok, "PASS", "FAIL")}  {name} — {detail}")
        If Not ok Then _fails += 1
    End Sub

    ' ── Signals ─────────────────────────────────────────────────────────────

    Private Function Sine(hz As Double, db As Double, seconds As Double) As Double()
        Dim n = CInt(Fs * seconds), a = SoundChain.DbToGain(db)
        Dim x(n - 1) As Double
        For i = 0 To n - 1
            x(i) = a * Math.Sin(2 * Math.PI * hz * i / Fs)
        Next
        Return x
    End Function

    ''' <summary>Speech-like: gliding pitch 90–220 Hz, 20 harmonics, syllables of 120–300 ms
    ''' with pauses, fricative noise bursts, background noise.</summary>
    Private Function Speech(seconds As Double, db As Double) As Double()
        Dim n = CInt(Fs * seconds)
        Dim x(n - 1) As Double
        Dim f0 = 140.0, phase(20) As Double
        Dim i = 0
        While i < n
            Dim syl = CInt(Fs * (0.12 + _rng.NextDouble() * 0.18))
            Dim pause = If(_rng.NextDouble() < 0.3, CInt(Fs * (0.05 + _rng.NextDouble() * 0.3)), CInt(Fs * 0.02))
            Dim fricative = _rng.NextDouble() < 0.25
            Dim target = 90 + _rng.NextDouble() * 130
            For k = 0 To syl - 1
                If i >= n Then Exit For
                f0 += (target - f0) * 0.0005
                Dim env = Math.Sin(Math.PI * k / syl)
                Dim v = 0.0
                If fricative Then
                    v = (_rng.NextDouble() * 2 - 1) * 0.3
                Else
                    For h = 1 To 20
                        phase(h) += 2 * Math.PI * f0 * h / Fs
                        ' Formant-ish emphasis around 500 Hz and 1500 Hz.
                        Dim fh = f0 * h
                        Dim formant = 1 / (1 + ((fh - 500) / 300) ^ 2) + 0.6 / (1 + ((fh - 1500) / 400) ^ 2)
                        v += Math.Sin(phase(h)) * formant / Math.Sqrt(h)
                    Next
                    v *= 0.25
                End If
                x(i) = v * env
                i += 1
            Next
            i += pause
        End While
        Return Normalise(AddNoise(x, -55), db)
    End Function

    ''' <summary>Music-like: 3–4 note chords (6 harmonics each, vibrato) changing every
    ''' 1–2 s, with a crescendo of 24 dB.</summary>
    Private Function Music(seconds As Double, db As Double) As Double()
        Dim n = CInt(Fs * seconds)
        Dim x(n - 1) As Double
        Dim i = 0
        While i < n
            Dim len = CInt(Fs * (1 + _rng.NextDouble()))
            Dim root = 110 * Math.Pow(2, _rng.Next(0, 24) / 12.0)
            Dim notes = {root, root * Math.Pow(2, 4 / 12.0), root * Math.Pow(2, 7 / 12.0), root * 2}
            Dim count = If(_rng.NextDouble() < 0.5, 3, 4)
            For k = 0 To len - 1
                If i >= n Then Exit For
                Dim t = i / CDbl(Fs)
                Dim v = 0.0
                For nIdx = 0 To count - 1
                    Dim f = notes(nIdx) * (1 + 0.003 * Math.Sin(2 * Math.PI * 5.5 * t))
                    For h = 1 To 6
                        v += Math.Sin(2 * Math.PI * f * h * t) / h
                    Next
                Next
                Dim crescendo = SoundChain.DbToGain(-24 + 24 * t / seconds)
                x(i) = v * crescendo * Math.Min(1, k / (Fs * 0.02))
                i += 1
            Next
        End While
        Return Normalise(x, db)
    End Function

    ''' <summary>A held sung note: one voice, 6 harmonics, vibrato ±30 cents, +6 dB over 3 s.</summary>
    Private Function HeldNote(hz As Double, db As Double) As Double()
        Dim n = Fs * 3
        Dim x(n - 1) As Double, phase = 0.0
        For i = 0 To n - 1
            Dim t = i / CDbl(Fs)
            phase += 2 * Math.PI * hz * Math.Pow(2, 0.025 * Math.Sin(2 * Math.PI * 5.5 * t)) / Fs
            Dim v = 0.0
            For h = 1 To 6
                v += Math.Sin(phase * h) / h
            Next
            x(i) = v * SoundChain.DbToGain(6 * t / 3) * Math.Min(1, t / 0.05)
        Next
        Return Normalise(x, db)
    End Function

    ''' <summary>The test-tone pattern: 300 ms beeps at 1 kHz, once a second, -18 dBFS.</summary>
    Private Function Beeps(seconds As Double) As Double()
        Dim n = CInt(Fs * seconds)
        Dim x(n - 1) As Double
        For i = 0 To n - 1
            Dim p = i Mod Fs
            If p < Fs * 3 \ 10 Then
                Dim ramp = Math.Min(1.0, Math.Min(p, Fs * 3 \ 10 - p) / (Fs * 0.005))
                x(i) = SoundChain.DbToGain(-18) * ramp * Math.Sin(2 * Math.PI * 1000 * i / Fs)
            End If
        Next
        Return x
    End Function

    ''' <summary>Howl: a tone growing from -40 to -6 dBFS over 1.5 s, then held.</summary>
    Private Function GrowingTone(hz As Double, seconds As Double) As Double()
        Dim n = CInt(Fs * seconds)
        Dim x(n - 1) As Double
        For i = 0 To n - 1
            Dim t = i / CDbl(Fs)
            Dim db = Math.Min(-6, -40 + 34 * t / 1.5)
            x(i) = SoundChain.DbToGain(db) * Math.Sin(2 * Math.PI * hz * t)
        Next
        Return x
    End Function

    Private Function AddNoise(x As Double(), db As Double) As Double()
        Dim a = SoundChain.DbToGain(db)
        For i = 0 To x.Length - 1
            x(i) += (_rng.NextDouble() * 2 - 1) * a
        Next
        Return x
    End Function

    Private Function Mix(a As Double(), b As Double()) As Double()
        Dim n = Math.Max(a.Length, b.Length)
        Dim x(n - 1) As Double
        For i = 0 To n - 1
            x(i) = If(i < a.Length, a(i), 0) + If(i < b.Length, b(i), 0)
        Next
        Return x
    End Function

    Private Function Normalise(x As Double(), peakDb As Double) As Double()
        Dim peak = x.Max(Function(v) Math.Abs(v))
        If peak = 0 Then Return x
        Dim g = SoundChain.DbToGain(peakDb) / peak
        For i = 0 To x.Length - 1
            x(i) *= g
        Next
        Return x
    End Function

    Private Function RmsDb(x As Double(), Optional from As Integer = 0) As Double
        Dim sum = 0.0
        For i = from To x.Length - 1
            sum += x(i) * x(i)
        Next
        Return SoundChain.GainToDb(Math.Sqrt(sum / Math.Max(1, x.Length - from)))
    End Function

    Private Function PeakDb(x As Double(), Optional from As Integer = 0) As Double
        Dim p = 0.0
        For i = from To x.Length - 1
            p = Math.Max(p, Math.Abs(x(i)))
        Next
        Return SoundChain.GainToDb(p)
    End Function

    ''' <summary>Measured gain of a biquad at hz: sine through it, RMS after settling.</summary>
    Private Function MeasuredGainDb(configure As Action(Of Biquad), hz As Double) As Double
        Dim bq As New Biquad()
        configure(bq)
        Dim x = Sine(hz, -6, 1)
        Dim y = x.Select(Function(v) bq.Process(v)).ToArray()
        Return RmsDb(y, Fs \ 2) - RmsDb(x, Fs \ 2)
    End Function

    ' ── Cases ───────────────────────────────────────────────────────────────

    Private Sub Filters()
        Dim hp As Action(Of Biquad) = Sub(b) b.SetHighPass(Fs, 100, 0.7071)
        Dim at100 = MeasuredGainDb(hp, 100), at50 = MeasuredGainDb(hp, 50), at1k = MeasuredGainDb(hp, 1000)
        Check("high-pass 100 Hz", Math.Abs(at100 + 3) < 0.5 AndAlso at50 < -10 AndAlso Math.Abs(at1k) < 0.2,
              $"100 Hz {at100:0.00} dB (≈-3), 50 Hz {at50:0.0} dB (<-10), 1 kHz {at1k:0.00} dB (≈0)")

        Dim pk As Action(Of Biquad) = Sub(b) b.SetPeaking(Fs, 3000, 1.0, 6)
        Dim p3k = MeasuredGainDb(pk, 3000), p300 = MeasuredGainDb(pk, 300)
        Check("presence +6 dB at 3 kHz", Math.Abs(p3k - 6) < 0.5 AndAlso Math.Abs(p300) < 0.5,
              $"3 kHz {p3k:0.00} dB (≈+6), 300 Hz {p300:0.00} dB (≈0)")

        Dim ls As Action(Of Biquad) = Sub(b) b.SetLowShelf(Fs, 200, 6)
        Dim l50 = MeasuredGainDb(ls, 50), l5k = MeasuredGainDb(ls, 5000)
        Check("low shelf +6 dB at 200 Hz", Math.Abs(l50 - 6) < 0.7 AndAlso Math.Abs(l5k) < 0.3,
              $"50 Hz {l50:0.00} dB (≈+6), 5 kHz {l5k:0.00} dB (≈0)")

        Dim hs As Action(Of Biquad) = Sub(b) b.SetHighShelf(Fs, 6000, 6)
        Dim h15k = MeasuredGainDb(hs, 15000), h200 = MeasuredGainDb(hs, 200)
        Check("high shelf +6 dB at 6 kHz", Math.Abs(h15k - 6) < 0.7 AndAlso Math.Abs(h200) < 0.3,
              $"15 kHz {h15k:0.00} dB (≈+6), 200 Hz {h200:0.00} dB (≈0)")

        Dim bq As New Biquad()
        bq.SetPeaking(Fs, 3000, 1.0, 6)
        Dim calc = bq.MagnitudeDb(Fs, 3000)
        Check("biquad MagnitudeDb matches the measurement", Math.Abs(calc - p3k) < 0.2, $"calculated {calc:0.00} dB, measured {p3k:0.00} dB")
    End Sub

    Private Sub Gate()
        Dim g As New NoiseGate(Fs)
        g.Configure(-40, 300)
        Dim quiet = Sine(1000, -60, 1).Select(Function(v) g.Process(v)).ToArray()
        Dim quietDb = RmsDb(quiet, Fs \ 2)
        Check("gate closes below the threshold", quietDb < -100, $"-60 dB input → {quietDb:0.0} dB output (< -100)")

        g = New NoiseGate(Fs)
        g.Configure(-40, 300)
        Dim loud = Sine(1000, -20, 1)
        Dim loudOut = loud.Select(Function(v) g.Process(v)).ToArray()
        Dim diff = RmsDb(loudOut, Fs \ 2) - RmsDb(loud, Fs \ 2)
        Check("gate passes signal above the threshold", Math.Abs(diff) < 0.1, $"-20 dB input changed by {diff:0.00} dB (≈0)")

        ' Release: after the loud part stops (gate fed silence), it closes within hold + release.
        For i = 0 To CInt(Fs * 0.05) + CInt(Fs * 0.3) + CInt(Fs * 0.03)
            g.Process(0)
        Next
        Check("gate closes within hold + release", Not g.IsOpen, "closed 380 ms after the signal stopped (50 ms hold + 300 ms release)")

        g.Configure(-90, 300)
        Dim offOut = Sine(1000, -80, 0.5).Select(Function(v) g.Process(v)).ToArray()
        Check("gate threshold -90 = off", RmsDb(offOut, Fs \ 4) > -84, $"-80 dB passes untouched ({RmsDb(offOut, Fs \ 4):0.0} dB)")
    End Sub

    Private Sub CompressorCurve()
        Dim c As New Compressor(Fs)
        c.Configure(-24, 4, 10, 200, 0)
        Dim loud = Sine(1000, -4, 1).Select(Function(v) c.Process(v)).ToArray()
        Dim outPeak = PeakDb(loud, Fs \ 2)
        Check("compressor 4:1 above threshold", Math.Abs(outPeak - -19) < 1.5,
              $"peak -4 dBFS (20 dB over -24) → {outPeak:0.0} dBFS (expected ≈ -24 + 20/4 = -19)")

        c = New Compressor(Fs)
        c.Configure(-24, 4, 10, 200, 0)
        Dim quiet = Sine(1000, -40, 1).Select(Function(v) c.Process(v)).ToArray()
        Dim quietPeak = PeakDb(quiet, Fs \ 2)
        Check("compressor unity below threshold", Math.Abs(quietPeak - -40) < 0.3, $"peak -40 dBFS → {quietPeak:0.00} dBFS")

        c.Configure(-24, 4, 10, 200, 6)
        Dim made = Sine(1000, -40, 1).Select(Function(v) c.Process(v)).ToArray()
        Check("compressor make-up gain", Math.Abs(PeakDb(made, Fs \ 2) - -34) < 0.3, $"-40 dBFS + 6 dB make-up → {PeakDb(made, Fs \ 2):0.00} dBFS")

        Dim curveOk = True
        For lvl = -60 To 0 Step 2
            Dim a = c.CurveDb(lvl), b = c.CurveDb(lvl + 2)
            If b > a + 0.000001 Then curveOk = False
        Next
        Check("compressor curve never adds gain as the level rises", curveOk, "static curve monotonic from -60 to 0 dB")
    End Sub

    Private Sub LimiterCeiling()
        Dim lim As New Limiter(Fs)
        lim.Configure(-1)
        Dim ceiling = SoundChain.DbToGain(-1)
        Dim worst = 0.0
        For i = 0 To Fs * 10
            Dim burst = If((i \ 4800) Mod 3 = 0, 4.0, 0.5)   ' +12 dBFS bursts
            Dim v = (_rng.NextDouble() * 2 - 1) * burst + If(i Mod 997 = 0, 8, 0)
            worst = Math.Max(worst, Math.Abs(lim.Process(v)))
        Next
        Check("limiter never exceeds the ceiling", worst <= ceiling + 0.000000001,
              $"10 s of +12 dBFS noise bursts and +18 dBFS spikes → peak {SoundChain.GainToDb(worst):0.000} dBFS (ceiling -1)")

        ' Whole chain, worst settings: +30 dB input gain, compressor off, maximum boost.
        Dim s As New BroadcastSoundSettings With {.InputGainDb = 30, .CompRatio = 1, .CompMakeupDb = 24,
            .LowShelfDb = 12, .PresenceDb = 12, .HighShelfDb = 12, .LimiterCeilingDb = -3, .FeedbackGuard = 0}
        For Each outRate In BroadcastSoundSettings.OutputRates
            s.OutputSampleRate = outRate
            Dim chain As New SoundChain(s)
            Dim maxOut = 0
            Dim block(SoundChain.BlockSamples - 1) As Single
            For b = 0 To 500
                For i = 0 To block.Length - 1
                    block(i) = CSng((_rng.NextDouble() * 2 - 1) * 0.9)
                Next
                For Each sample In chain.Process(block, block.Length)
                    maxOut = Math.Max(maxOut, Math.Abs(CInt(sample)))
                Next
            Next
            Dim limit = SoundChain.DbToGain(-3) * 32767 + 1
            Check($"whole chain never exceeds the ceiling at {outRate} Hz", maxOut <= limit,
                  $"peak {SoundChain.GainToDb(maxOut / 32767.0):0.00} dBFS with +30 dB gain and +12 dB EQ (ceiling -3)")
        Next
    End Sub

    ''' <summary>Runs a signal through a guard; returns the time of the first firing (s) or -1.</summary>
    Private Function GuardFiresAt(x As Double(), sensitivity As Integer) As Double
        Dim g As New FeedbackGuard(Fs)
        g.Configure(sensitivity)
        Dim firedAt = -1.0
        Dim i = 0
        AddHandler g.Fired, Sub(s, hz) If firedAt < 0 Then firedAt = i / CDbl(Fs)
        For i = 0 To x.Length - 1
            g.Analyse(x(i))
            g.NextGain()
        Next
        Return firedAt
    End Function

    Private Sub FeedbackGuardCases()
        Dim howl = Mix(GrowingTone(2500, 4), Speech(4, -12))
        Dim t = GuardFiresAt(howl, 5)
        Check("feedback guard fires on a growing tone (with speech)", t > 0 AndAlso t < 2.5, $"fired at {t:0.00} s (tone grows for 1.5 s)")

        Dim tLow = GuardFiresAt(Mix(GrowingTone(800, 4), Speech(4, -12)), 5)
        Check("feedback guard fires on a growing 800 Hz tone", tLow > 0 AndAlso tLow < 2.5, $"fired at {tLow:0.00} s")

        ' A loop that already saturated: steady (not growing) pure tone, limiter pinned.
        Dim tSteady = GuardFiresAt(Mix(Sine(2500, -6, 5), Speech(5, -12)), 5)
        Check("feedback guard fires on a steady saturated howl (not growing)", tSteady > 0 AndAlso tSteady < 3,
              $"fired at {tSteady:0.00} s")

        Dim tOff = GuardFiresAt(howl, 0)
        Check("feedback guard sensitivity 0 = off", tOff < 0, If(tOff < 0, "never fired", $"fired at {tOff:0.00} s"))

        For Each sens In {5, 10}
            Dim ts = GuardFiresAt(Speech(30, -6), sens)
            Check($"feedback guard ignores speech (sensitivity {sens})", ts < 0, If(ts < 0, "30 s, never fired", $"fired at {ts:0.00} s"))
            Dim tm = GuardFiresAt(Music(30, -6), sens)
            Check($"feedback guard ignores music with a crescendo (sensitivity {sens})", tm < 0, If(tm < 0, "30 s, never fired", $"fired at {tm:0.00} s"))
            Dim tb = GuardFiresAt(Beeps(30), sens)
            Check($"feedback guard ignores the test tone (sensitivity {sens})", tb < 0, If(tb < 0, "30 s, never fired", $"fired at {tb:0.00} s"))
            Dim th = GuardFiresAt(HeldNote(440, -6), sens)
            Check($"feedback guard ignores a held sung note, +6 dB over 3 s (sensitivity {sens})", th < 0,
                  If(th < 0, "never fired", $"fired at {th:0.00} s"))
        Next

        ' Mute: once fired, the output gain goes to 0 and comes back after about 4 s.
        Dim g As New FeedbackGuard(Fs)
        g.Configure(5)
        Dim gains As New List(Of Double)
        For Each v In Mix(GrowingTone(2500, 9), Speech(9, -12))
            g.Analyse(v)
            gains.Add(g.NextGain())
        Next
        Dim minGain = gains.Min()
        Dim last = gains(gains.Count - 1)
        Check("feedback guard mutes, then fades back in", minGain < 0.001 AndAlso g.FiredCount >= 1,
              $"min gain {minGain:0.000}, fired {g.FiredCount} time(s), gain at 9 s {last:0.00}")
    End Sub

    Private Sub DecimatorCases()
        For Each factor In {2, 3}
            Dim d As New Decimator(factor)
            Dim pass = Sine(1000, -6, 1)
            Dim outPass As New List(Of Double)
            For Each v In pass
                Dim y As Double
                If d.Push(v, y) Then outPass.Add(y)
            Next
            Dim gain = RmsDb(outPass.ToArray(), outPass.Count \ 2) - RmsDb(pass, Fs \ 2)
            Dim d2 As New Decimator(factor)
            Dim stopHz = Fs / factor * 0.75     ' above the new Nyquist frequency
            Dim outStop As New List(Of Double)
            For Each v In Sine(stopHz, -6, 1)
                Dim y As Double
                If d2.Push(v, y) Then outStop.Add(y)
            Next
            Dim aliased = RmsDb(outStop.ToArray(), outStop.Count \ 2) - RmsDb(Sine(stopHz, -6, 1), Fs \ 2)
            Check($"decimate 48 kHz → {Fs \ factor} Hz", Math.Abs(gain) < 0.2 AndAlso aliased < -40,
                  $"1 kHz {gain:0.00} dB (≈0), {stopHz:0} Hz (would alias) {aliased:0.0} dB (< -40)")
        Next
    End Sub

    Private Sub ChainIntegrity()
        ' Test tone through the default chain at each output outRate: still 1 kHz, no gaps.
        For Each outRate In BroadcastSoundSettings.OutputRates
            ' Guard off: a steady 2 s pure tone is exactly what the guard's sustained-howl
            ' rule mutes (FeedbackGuardCases covers the guard). This case checks resampling.
            Dim s As New BroadcastSoundSettings With {.OutputSampleRate = outRate, .FeedbackGuard = 0}
            Dim chain As New SoundChain(s)
            Dim samples As New List(Of Short)
            Dim x = Sine(1000, -18, 2)
            Dim block(SoundChain.BlockSamples - 1) As Single
            For b = 0 To x.Length \ block.Length - 1
                For i = 0 To block.Length - 1
                    block(i) = CSng(x(b * block.Length + i))
                Next
                samples.AddRange(chain.Process(block, block.Length))
            Next
            Dim expected = x.Length \ (48000 \ outRate)
            Dim tail = samples.Skip(samples.Count \ 2).ToArray()
            Dim crossings = 0
            For i = 1 To tail.Length - 1
                If (tail(i - 1) < 0) <> (tail(i) < 0) Then crossings += 1
            Next
            Dim hz = crossings / 2.0 / (tail.Length / CDbl(outRate))
            Check($"chain keeps a 1 kHz tone at {outRate} Hz", samples.Count = expected AndAlso Math.Abs(hz - 1000) < 5,
                  $"{samples.Count}/{expected} samples, measured {hz:0.0} Hz")
        Next
    End Sub

    ' ── Fan-out ─────────────────────────────────────────────────────────────

    Private Class RecordingSink
        Implements IBroadcastListenerSink
        Public ReadOnly Seqs As New List(Of UInteger)
        Public ReadOnly Delays As New List(Of Double)
        Public Texts As Integer
        Public SendDelayMs As Integer
        Public PushTimes As Concurrent.ConcurrentDictionary(Of UInteger, Long)

        Public Async Function SendBinaryAsync(data As Byte(), ct As CancellationToken) As Task Implements IBroadcastListenerSink.SendBinaryAsync
            Dim seq = BitConverter.ToUInt32(data, 0)
            SyncLock Seqs
                Seqs.Add(seq)
            End SyncLock
            Dim pushed As Long
            If PushTimes IsNot Nothing AndAlso PushTimes.TryGetValue(seq, pushed) Then
                Delays.Add((Diagnostics.Stopwatch.GetTimestamp() - pushed) * 1000.0 / Diagnostics.Stopwatch.Frequency)
            End If
            If SendDelayMs > 0 Then Await Task.Delay(SendDelayMs, ct)
        End Function

        Public Function SendTextAsync(text As String, ct As CancellationToken) As Task Implements IBroadcastListenerSink.SendTextAsync
            Interlocked.Increment(Texts)
            Return Task.CompletedTask
        End Function
    End Class

    Private Async Function FanOut() As Task
        Dim cfg As New AudioBroadcastConfig With {.Source = BroadcastSourceKind.WebMic}
        cfg.EnsureDefaults()
        Dim opts As New ServerOptions With {.AudioBroadcastProvider = Function() cfg}
        Using svc As New AudioBroadcastService(opts)
            Dim mic As New RecordingSink()
            svc.AttachWebMicSender(mic)
            Dim pushTimes As New Concurrent.ConcurrentDictionary(Of UInteger, Long)
            Dim fast As New RecordingSink With {.PushTimes = pushTimes}
            Dim slow As New RecordingSink With {.SendDelayMs = 200}
            Using cts As New CancellationTokenSource()
                Dim tFast = svc.RunListenerAsync(fast, "test-fast", cts.Token)
                Dim tSlow = svc.RunListenerAsync(slow, "test-slow", cts.Token)
                Await Task.Delay(100)
                ' 3 s of 10 ms PCM16 frames at 48 kHz, paced in real time.
                Dim frame(SoundChain.BlockSamples * 2 - 1) As Byte
                Dim sw = Diagnostics.Stopwatch.StartNew()
                For f = 1 To 300
                    For i = 0 To SoundChain.BlockSamples - 1
                        Dim v = CShort(8000 * Math.Sin(2 * Math.PI * 1000 * (f * SoundChain.BlockSamples + i) / Fs))
                        frame(i * 2) = CByte(v And &HFF)
                        frame(i * 2 + 1) = CByte((v >> 8) And &HFF)
                    Next
                    pushTimes(CUInt(f)) = Diagnostics.Stopwatch.GetTimestamp()
                    svc.PushWebMicPcm(mic, frame, frame.Length)
                    Dim wait = f * 10 - sw.ElapsedMilliseconds
                    If wait > 0 Then Await Task.Delay(CInt(wait))
                Next
                Await Task.Delay(300)
                cts.Cancel()
                Try : Await Task.WhenAll(tFast, tSlow) : Catch ex As OperationCanceledException : End Try
            End Using
            Dim gapsFast = 0
            For i = 1 To fast.Seqs.Count - 1
                If fast.Seqs(i) <> fast.Seqs(i - 1) + 1UI Then gapsFast += 1
            Next
            Check("fan-out: the fast listener gets every frame in order", fast.Seqs.Count = 300 AndAlso gapsFast = 0,
                  $"{fast.Seqs.Count}/300 frames, {gapsFast} gap(s)")
            Check("fan-out: the slow listener drops its own oldest frames", slow.Seqs.Count < 100,
                  $"slow listener (200 ms per send) got {slow.Seqs.Count} frames — it did not hold up the others")
            Dim avg = If(fast.Delays.Count > 0, fast.Delays.Average(), -1)
            Dim p99 = If(fast.Delays.Count > 0, fast.Delays.OrderBy(Function(d) d).ElementAt(CInt(fast.Delays.Count * 0.99) - 1), -1)
            Check("fan-out: server delay for the fast listener", avg >= 0 AndAlso p99 < 20,
                  $"push → send: mean {avg:0.00} ms, 99th percentile {p99:0.00} ms (< 20)")
            Check("fan-out: each listener gets the hello message", fast.Texts >= 1 AndAlso slow.Texts >= 1, $"fast {fast.Texts}, slow {slow.Texts}")

            ' A frame from a sender that is not the current one is ignored.
            Dim intruder As New RecordingSink()
            Dim before = svc.Receiving
            Thread.Sleep(1100)
            svc.PushWebMicPcm(intruder, New Byte(959) {}, 960)
            Check("web mic: only the current sender is heard", Not svc.Receiving, "a frame from another socket was ignored")
        End Using
    End Function
End Module
