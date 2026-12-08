Imports EveryTongue.Models

Namespace Services.Broadcast

    ''' <summary>
    ''' The broadcast sound chain, run ONCE on the server before fan-out
    ''' (AUDIO_BROADCAST_PLAN.md "Sound chain"):
    '''   input gain → high-pass → noise gate → EQ (low shelf, presence, high shelf)
    '''   → compressor → limiter → feedback guard → resample to the output rate.
    ''' Input is mono float at 48 kHz in 10 ms blocks (480 samples); output is
    ''' 16-bit PCM at the output rate. Dials change live through Apply() — filter
    ''' state is kept, so a dial move does not click.
    ''' The feedback guard listens to the signal after the high-pass filter (before
    ''' the compressor flattens a growing howl) and mutes only the broadcast output.
    ''' </summary>
    Public Class SoundChain
        Public Const InputRate As Integer = 48000
        Public Const BlockSamples As Integer = 480

        Private ReadOnly _lock As New Object()
        Private _settings As BroadcastSoundSettings
        Private _inputGain As Double = 1
        Private ReadOnly _hpf As New Biquad()
        Private _hpfOn As Boolean
        Private ReadOnly _gate As New NoiseGate(InputRate)
        Private ReadOnly _lowShelf As New Biquad()
        Private ReadOnly _presence As New Biquad()
        Private ReadOnly _highShelf As New Biquad()
        Private ReadOnly _comp As New Compressor(InputRate)
        Private ReadOnly _limiter As New Limiter(InputRate)
        Private ReadOnly _guard As New FeedbackGuard(InputRate)
        Private _decimator As Decimator
        Private _outputRate As Integer

        ' Meters (peak since the last ReadMeters call).
        Private _inPeak As Double
        Private _outPeak As Double
        Private _maxReductionDb As Double

        ''' <summary>Raised (on the processing thread) when the feedback guard mutes the broadcast.</summary>
        Public Event FeedbackGuardFired As EventHandler(Of Double)

        Public Sub New(settings As BroadcastSoundSettings)
            AddHandler _guard.Fired, Sub(s, hz) RaiseEvent FeedbackGuardFired(Me, hz)
            Apply(settings)
        End Sub

        Public ReadOnly Property OutputRate As Integer
            Get
                SyncLock _lock
                    Return _outputRate
                End SyncLock
            End Get
        End Property

        ''' <summary>Samples per 10 ms block at the output rate.</summary>
        Public ReadOnly Property OutputBlockSamples As Integer
            Get
                Return OutputRate \ 100
            End Get
        End Property

        Public Sub Apply(settings As BroadcastSoundSettings)
            Dim s = settings.Clone()
            s.Clamp()
            SyncLock _lock
                _settings = s
                _inputGain = DbToGain(s.InputGainDb)
                _hpfOn = s.HighPassHz > 0
                If _hpfOn Then _hpf.SetHighPass(InputRate, s.HighPassHz, 0.7071)
                _gate.Configure(s.GateThresholdDb, s.GateReleaseMs)
                _lowShelf.SetLowShelf(InputRate, 200, s.LowShelfDb)
                _presence.SetPeaking(InputRate, s.PresenceHz, 1.0, s.PresenceDb)
                _highShelf.SetHighShelf(InputRate, 6000, s.HighShelfDb)
                _comp.Configure(s.CompThresholdDb, s.CompRatio, s.CompAttackMs, s.CompReleaseMs, s.CompMakeupDb)
                _limiter.Configure(s.LimiterCeilingDb)
                _guard.Configure(s.FeedbackGuard)
                If _decimator Is Nothing OrElse _outputRate <> s.OutputSampleRate Then
                    _outputRate = s.OutputSampleRate
                    _decimator = New Decimator(InputRate \ _outputRate)
                End If
            End SyncLock
        End Sub

        ''' <summary>Runs one block through the chain. Returns the PCM16 samples at the
        ''' output rate (BlockSamples / decimation factor for a full block).</summary>
        Public Function Process(block As Single(), count As Integer) As Short()
            SyncLock _lock
                Dim out As New List(Of Short)(count)
                For i = 0 To count - 1
                    Dim raw As Double = block(i)
                    Dim a = Math.Abs(raw)
                    If a > _inPeak Then _inPeak = a
                    Dim x = raw * _inputGain
                    If _hpfOn Then x = _hpf.Process(x)
                    _guard.Analyse(x)
                    x = _gate.Process(x)
                    x = _lowShelf.Process(x)
                    x = _presence.Process(x)
                    x = _highShelf.Process(x)
                    x = _comp.Process(x)
                    If _comp.ReductionDb > _maxReductionDb Then _maxReductionDb = _comp.ReductionDb
                    x = _limiter.Process(x)
                    x *= _guard.NextGain()
                    Dim y As Double
                    If _decimator.Push(x, y) Then
                        ' The decimation filter can overshoot a little: clamp to the ceiling.
                        If y > _limiter.Ceiling Then y = _limiter.Ceiling
                        If y < -_limiter.Ceiling Then y = -_limiter.Ceiling
                        Dim ay = Math.Abs(y)
                        If ay > _outPeak Then _outPeak = ay
                        out.Add(CShort(Math.Round(y * 32767.0)))
                    End If
                Next
                Return out.ToArray()
            End SyncLock
        End Function

        ''' <summary>The noise gate's current state (diagnostics; does not reset meters).</summary>
        Public ReadOnly Property GateIsOpen As Boolean
            Get
                SyncLock _lock
                    Return _gate.IsOpen
                End SyncLock
            End Get
        End Property

        ''' <summary>Peak meters since the last call, then reset.</summary>
        Public Function ReadMeters() As BroadcastMeters
            SyncLock _lock
                Dim m As New BroadcastMeters With {
                    .InputPeakDb = GainToDb(_inPeak),
                    .OutputPeakDb = GainToDb(_outPeak),
                    .GainReductionDb = _maxReductionDb,
                    .GateOpen = _gate.IsOpen,
                    .FeedbackGuardActive = _guard.IsMuting,
                    .FeedbackGuardCount = _guard.FiredCount}
                _inPeak = 0 : _outPeak = 0 : _maxReductionDb = 0
                Return m
            End SyncLock
        End Function

        Public Shared Function DbToGain(db As Double) As Double
            Return Math.Pow(10, db / 20.0)
        End Function

        Public Shared Function GainToDb(g As Double) As Double
            If g <= 0.000001 Then Return -120
            Return 20 * Math.Log10(g)
        End Function
    End Class

    ''' <summary>Meter snapshot for the admin page.</summary>
    Public Class BroadcastMeters
        Public Property InputPeakDb As Double
        Public Property OutputPeakDb As Double
        Public Property GainReductionDb As Double
        Public Property GateOpen As Boolean
        Public Property FeedbackGuardActive As Boolean
        Public Property FeedbackGuardCount As Integer
    End Class

    ''' <summary>RBJ-cookbook biquad (transposed direct form II, double state).</summary>
    Public Class Biquad
        Private _b0 As Double = 1, _b1 As Double, _b2 As Double, _a1 As Double, _a2 As Double
        Private _z1 As Double, _z2 As Double

        Public Sub SetHighPass(fs As Double, f As Double, q As Double)
            Dim w = 2 * Math.PI * f / fs, cw = Math.Cos(w), alpha = Math.Sin(w) / (2 * q)
            SetNormalised((1 + cw) / 2, -(1 + cw), (1 + cw) / 2, 1 + alpha, -2 * cw, 1 - alpha)
        End Sub

        Public Sub SetPeaking(fs As Double, f As Double, q As Double, gainDb As Double)
            Dim a = Math.Pow(10, gainDb / 40), w = 2 * Math.PI * f / fs, cw = Math.Cos(w), alpha = Math.Sin(w) / (2 * q)
            SetNormalised(1 + alpha * a, -2 * cw, 1 - alpha * a, 1 + alpha / a, -2 * cw, 1 - alpha / a)
        End Sub

        Public Sub SetLowShelf(fs As Double, f As Double, gainDb As Double)
            Dim a = Math.Pow(10, gainDb / 40), w = 2 * Math.PI * f / fs, cw = Math.Cos(w)
            Dim alpha = Math.Sin(w) / 2 * Math.Sqrt(2), sa = 2 * Math.Sqrt(a) * alpha
            SetNormalised(a * ((a + 1) - (a - 1) * cw + sa), 2 * a * ((a - 1) - (a + 1) * cw), a * ((a + 1) - (a - 1) * cw - sa),
                          (a + 1) + (a - 1) * cw + sa, -2 * ((a - 1) + (a + 1) * cw), (a + 1) + (a - 1) * cw - sa)
        End Sub

        Public Sub SetHighShelf(fs As Double, f As Double, gainDb As Double)
            Dim a = Math.Pow(10, gainDb / 40), w = 2 * Math.PI * f / fs, cw = Math.Cos(w)
            Dim alpha = Math.Sin(w) / 2 * Math.Sqrt(2), sa = 2 * Math.Sqrt(a) * alpha
            SetNormalised(a * ((a + 1) + (a - 1) * cw + sa), -2 * a * ((a - 1) + (a + 1) * cw), a * ((a + 1) + (a - 1) * cw - sa),
                          (a + 1) - (a - 1) * cw + sa, 2 * ((a - 1) - (a + 1) * cw), (a + 1) - (a - 1) * cw - sa)
        End Sub

        Private Sub SetNormalised(b0 As Double, b1 As Double, b2 As Double, a0 As Double, a1 As Double, a2 As Double)
            _b0 = b0 / a0 : _b1 = b1 / a0 : _b2 = b2 / a0 : _a1 = a1 / a0 : _a2 = a2 / a0
        End Sub

        Public Function Process(x As Double) As Double
            Dim y = _b0 * x + _z1
            _z1 = _b1 * x - _a1 * y + _z2
            _z2 = _b2 * x - _a2 * y
            Return y
        End Function

        ''' <summary>Magnitude response in dB at frequency f (for tests and the admin page).</summary>
        Public Function MagnitudeDb(fs As Double, f As Double) As Double
            Dim w = 2 * Math.PI * f / fs
            Dim nr = _b0 + _b1 * Math.Cos(w) + _b2 * Math.Cos(2 * w), ni = -_b1 * Math.Sin(w) - _b2 * Math.Sin(2 * w)
            Dim dr = 1 + _a1 * Math.Cos(w) + _a2 * Math.Cos(2 * w), di = -_a1 * Math.Sin(w) - _a2 * Math.Sin(2 * w)
            Return 10 * Math.Log10((nr * nr + ni * ni) / (dr * dr + di * di))
        End Function
    End Class

    ''' <summary>Noise gate: opens above the threshold (1 ms attack), holds 50 ms,
    ''' then closes over the release time. Threshold -90 dB = off.</summary>
    Public Class NoiseGate
        Private ReadOnly _fs As Double
        Private _thr As Double
        Private _off As Boolean
        Private _env As Double
        Private _gain As Double = 1
        Private _hold As Integer
        Private ReadOnly _holdSamples As Integer
        Private ReadOnly _envAttack As Double, _envRelease As Double
        Private ReadOnly _openStep As Double
        Private _closeStep As Double

        Public Sub New(fs As Double)
            _fs = fs
            _holdSamples = CInt(fs * 0.05)
            _envAttack = Math.Exp(-1 / (0.001 * fs))
            _envRelease = Math.Exp(-1 / (0.02 * fs))
            _openStep = 1 / (0.002 * fs)
        End Sub

        Public ReadOnly Property IsOpen As Boolean
            Get
                Return _off OrElse _gain > 0.5
            End Get
        End Property

        Public Sub Configure(thresholdDb As Double, releaseMs As Double)
            _off = thresholdDb <= -90
            _thr = SoundChain.DbToGain(thresholdDb)
            _closeStep = 1 / (Math.Max(1, releaseMs) / 1000 * _fs)
        End Sub

        Public Function Process(x As Double) As Double
            If _off Then
                _gain = 1
                Return x
            End If
            Dim a = Math.Abs(x)
            _env = If(a > _env, _envAttack * _env + (1 - _envAttack) * a, _envRelease * _env + (1 - _envRelease) * a)
            If _env >= _thr Then
                _hold = _holdSamples
                _gain = Math.Min(1, _gain + _openStep)
            ElseIf _hold > 0 Then
                _hold -= 1
            Else
                _gain = Math.Max(0, _gain - _closeStep)
            End If
            Return x * _gain
        End Function
    End Class

    ''' <summary>Feed-forward peak compressor with a 6 dB soft knee and make-up gain.
    ''' Ratio 1 = no compression (make-up gain still applies).</summary>
    Public Class Compressor
        Private ReadOnly _fs As Double
        Private _thrDb As Double, _ratio As Double, _makeup As Double
        Private _att As Double, _rel As Double
        Private _env As Double
        Private Const KneeDb As Double = 6

        Public Sub New(fs As Double)
            _fs = fs
        End Sub

        ''' <summary>Gain reduction of the last sample, in dB (positive number).</summary>
        Public Property ReductionDb As Double

        Public Sub Configure(thresholdDb As Double, ratio As Double, attackMs As Double, releaseMs As Double, makeupDb As Double)
            _thrDb = thresholdDb
            _ratio = Math.Max(1, ratio)
            _makeup = makeupDb
            _att = Math.Exp(-1 / (Math.Max(0.1, attackMs) / 1000 * _fs))
            _rel = Math.Exp(-1 / (Math.Max(1, releaseMs) / 1000 * _fs))
        End Sub

        ''' <summary>Static curve: gain change in dB (≤ 0) for a detector level in dB.</summary>
        Public Function CurveDb(levelDb As Double) As Double
            Dim over = levelDb - _thrDb
            Dim slope = 1 / _ratio - 1
            If 2 * over < -KneeDb Then Return 0
            If 2 * Math.Abs(over) <= KneeDb Then Return slope * (over + KneeDb / 2) ^ 2 / (2 * KneeDb)
            Return slope * over
        End Function

        Public Function Process(x As Double) As Double
            Dim a = Math.Abs(x)
            _env = If(a > _env, _att * _env + (1 - _att) * a, _rel * _env + (1 - _rel) * a)
            Dim gr = CurveDb(SoundChain.GainToDb(_env))
            ReductionDb = -gr
            Return x * SoundChain.DbToGain(gr + _makeup)
        End Function
    End Class

    ''' <summary>Peak limiter with 1 ms look-ahead (fast attack, 80 ms release) and a
    ''' final hard clamp — the output NEVER exceeds the ceiling (protects ears).</summary>
    Public Class Limiter
        Private ReadOnly _delay As Double()
        Private _pos As Integer
        Private _gain As Double = 1
        Private ReadOnly _attack As Double, _release As Double

        Public Sub New(fs As Double)
            _delay = New Double(CInt(fs * 0.001) - 1) {}
            _attack = Math.Exp(-1 / (0.0002 * fs))
            _release = Math.Exp(-1 / (0.08 * fs))
        End Sub

        ''' <summary>Linear ceiling (0..1).</summary>
        Public ReadOnly Property Ceiling As Double = SoundChain.DbToGain(-1)

        Public Sub Configure(ceilingDb As Double)
            _Ceiling = SoundChain.DbToGain(ceilingDb)
        End Sub

        Public Function Process(x As Double) As Double
            Dim delayed = _delay(_pos)
            _delay(_pos) = x
            _pos = (_pos + 1) Mod _delay.Length
            Dim peak = Math.Abs(delayed)
            For Each v In _delay
                Dim a = Math.Abs(v)
                If a > peak Then peak = a
            Next
            Dim target = If(peak > _Ceiling, _Ceiling / peak, 1.0)
            _gain = If(target < _gain, _attack * _gain + (1 - _attack) * target, _release * _gain + (1 - _release) * target)
            Dim y = delayed * _gain
            If y > _Ceiling Then y = _Ceiling
            If y < -_Ceiling Then y = -_Ceiling
            Return y
        End Function
    End Class

    ''' <summary>
    ''' Feedback guard ("Headphones only" in the plan): a phone speaker near a microphone
    ''' makes a loop phone → mic → broadcast → phone that builds up as one growing tone.
    ''' Every 10 ms a 1024-point spectrum (200–8000 Hz) is checked for ONE narrow peak
    ''' that holds most of the energy, has no strong harmonics (a pure tone), stays at
    ''' the same frequency, and keeps GROWING. Speech (moving pitch, many harmonics),
    ''' music (chords), a held sung note (harmonics) and a steady test tone (does not
    ''' grow) do not match. When it matches, the broadcast output is muted
    ''' for 3 s (20 ms fade out, 1 s fade in) — the PA and livestream are not touched.
    ''' Sensitivity 0 = off, 1 = least sensitive … 10 = most sensitive.
    ''' </summary>
    Public Class FeedbackGuard
        Private Const N As Integer = 1024
        Private ReadOnly _fs As Double
        Private ReadOnly _ring(N - 1) As Double
        Private _ringPos As Integer
        Private _sinceAnalysis As Integer
        Private ReadOnly _hop As Integer
        Private ReadOnly _window(N - 1) As Double
        Private ReadOnly _re(N - 1) As Double, _im(N - 1) As Double
        Private ReadOnly _loBin As Integer, _hiBin As Integer

        Private _sensitivity As Integer
        Private _dominance As Double, _persistFrames As Integer, _riseDb As Double

        Private _candBin As Integer = -1
        Private ReadOnly _candLevels As New List(Of Double)

        ' Output gain state
        Private _gain As Double = 1
        Private _muteSamplesLeft As Integer
        Private ReadOnly _muteSamples As Integer
        Private ReadOnly _fadeOutStep As Double, _fadeInStep As Double

        Public Event Fired As EventHandler(Of Double)

        Public Property FiredCount As Integer

        Public Sub New(fs As Double)
            _fs = fs
            _hop = CInt(fs / 100)
            _muteSamples = CInt(fs * 3)
            _fadeOutStep = 1 / (0.02 * fs)
            _fadeInStep = 1 / (1.0 * fs)
            For i = 0 To N - 1
                _window(i) = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1))
            Next
            _loBin = CInt(Math.Ceiling(200 * N / fs))
            _hiBin = CInt(Math.Floor(8000 * N / fs))
        End Sub

        Public ReadOnly Property IsMuting As Boolean
            Get
                Return _muteSamplesLeft > 0 OrElse _gain < 0.999
            End Get
        End Property

        Public Sub Configure(sensitivity As Integer)
            _sensitivity = Math.Max(0, Math.Min(10, sensitivity))
            Dim s = Math.Max(1, _sensitivity) - 1
            _dominance = 0.9 - 0.05 * s
            _persistFrames = CInt(Math.Round((1000 - 70 * s) / 10.0))
            _riseDb = 9 - 0.5 * s
            If _sensitivity = 0 Then
                _candBin = -1
                _candLevels.Clear()
            End If
        End Sub

        ''' <summary>Feed one analysis sample (post high-pass, pre compressor).</summary>
        Public Sub Analyse(x As Double)
            _ring(_ringPos) = x
            _ringPos = (_ringPos + 1) Mod N
            _sinceAnalysis += 1
            If _sinceAnalysis < _hop Then Return
            _sinceAnalysis = 0
            If _sensitivity = 0 Then Return
            AnalyseFrame()
        End Sub

        ''' <summary>Gain to apply to the current output sample (call once per sample).</summary>
        Public Function NextGain() As Double
            If _muteSamplesLeft > 0 Then
                _muteSamplesLeft -= 1
                _gain = Math.Max(0, _gain - _fadeOutStep)
            ElseIf _gain < 1 Then
                _gain = Math.Min(1, _gain + _fadeInStep)
            End If
            Return _gain
        End Function

        Private Sub AnalyseFrame()
            For i = 0 To N - 1
                _re(i) = _ring((_ringPos + i) Mod N) * _window(i)
                _im(i) = 0
            Next
            Fft.Transform(_re, _im)
            Dim total = 0.0, best = 0.0, bestBin = -1
            For k = _loBin To _hiBin
                Dim p = _re(k) * _re(k) + _im(k) * _im(k)
                total += p
                If p > best Then best = p : bestBin = k
            Next
            If bestBin < 0 OrElse total <= 0 Then
                ResetCandidate()
                Return
            End If
            Dim peakPower = best
            If bestBin > _loBin Then peakPower += _re(bestBin - 1) ^ 2 + _im(bestBin - 1) ^ 2
            If bestBin < _hiBin Then peakPower += _re(bestBin + 1) ^ 2 + _im(bestBin + 1) ^ 2
            ' Sine amplitude from the Hann-windowed peak bin: |X| ≈ A·N/4.
            Dim levelDb = SoundChain.GainToDb(Math.Sqrt(best) * 4 / N)
            ' A howl is a PURE tone; a voice or an instrument holding a note has strong
            ' 2nd/3rd harmonics. More than -10 dB of harmonic energy = not a howl.
            Dim harmonics = 0.0
            For h = 2 To 3
                For d = -1 To 1
                    Dim k = bestBin * h + d
                    If k > 0 AndAlso k < N \ 2 Then harmonics += _re(k) ^ 2 + _im(k) ^ 2
                Next
            Next
            Dim isTone = peakPower / total >= _dominance AndAlso levelDb > -45 AndAlso harmonics < peakPower * 0.1
            If Not isTone OrElse _muteSamplesLeft > 0 Then
                ResetCandidate()
                Return
            End If
            If _candBin < 0 OrElse Math.Abs(bestBin - _candBin) > 1 Then
                ResetCandidate()
                _candBin = bestBin
            End If
            _candLevels.Add(levelDb)
            If _candLevels.Count < _persistFrames Then Return
            ' Growth: the last 100 ms against 50–150 ms after the tone appeared (skips the
            ' onset, where the analysis window only partly holds the tone).
            Dim early = _candLevels.Skip(5).Take(10).Average()
            Dim recent = _candLevels.Skip(_candLevels.Count - 10).Average()
            If recent - early >= _riseDb Then
                Fire()
                Return
            End If
            ' A loop that has already saturated (limiter pinned) stops growing, so the
            ' rise test never passes: a pure tone held a further second at a strong level
            ' is a howl too. (The test tone beeps for 300 ms; sung or played notes carry
            ' harmonics and are not "pure" above.)
            If _candLevels.Count >= _persistFrames + SustainExtraFrames AndAlso
               _candLevels.Skip(_candLevels.Count - 50).Average() > SustainMinDb Then
                Fire()
            End If
        End Sub

        ''' <summary>Extra analysis frames (10 ms each) a steady pure tone must last beyond the growth window.</summary>
        Private Const SustainExtraFrames As Integer = 100
        ''' <summary>Level a steady pure tone must hold to count as a saturated loop.</summary>
        Private Const SustainMinDb As Double = -30

        Private Sub Fire()
            Dim hz = _candBin * _fs / N
            ResetCandidate()
            _muteSamplesLeft = _muteSamples
            FiredCount += 1
            RaiseEvent Fired(Me, hz)
        End Sub

        Private Sub ResetCandidate()
            _candBin = -1
            _candLevels.Clear()
        End Sub
    End Class

    ''' <summary>In-place iterative radix-2 FFT (length must be a power of two).</summary>
    Public Module Fft
        Public Sub Transform(re As Double(), im As Double())
            Dim n = re.Length
            Dim j = 0
            For i = 1 To n - 1
                Dim bit = n >> 1
                While (j And bit) <> 0
                    j = j Xor bit
                    bit >>= 1
                End While
                j = j Xor bit
                If i < j Then
                    Dim t = re(i) : re(i) = re(j) : re(j) = t
                    t = im(i) : im(i) = im(j) : im(j) = t
                End If
            Next
            Dim len = 2
            While len <= n
                Dim ang = -2 * Math.PI / len
                Dim wr = Math.Cos(ang), wi = Math.Sin(ang)
                For i = 0 To n - 1 Step len
                    Dim cr = 1.0, ci = 0.0
                    For k = 0 To len \ 2 - 1
                        Dim ar = re(i + k + len \ 2) * cr - im(i + k + len \ 2) * ci
                        Dim ai = re(i + k + len \ 2) * ci + im(i + k + len \ 2) * cr
                        re(i + k + len \ 2) = re(i + k) - ar
                        im(i + k + len \ 2) = im(i + k) - ai
                        re(i + k) += ar
                        im(i + k) += ai
                        Dim nr = cr * wr - ci * wi
                        ci = cr * wi + ci * wr
                        cr = nr
                    Next
                Next
                len <<= 1
            End While
        End Sub
    End Module

    ''' <summary>Integer-factor decimator: windowed-sinc low-pass (63 taps, cut-off at
    ''' 90 % of the new Nyquist frequency), then every Nth sample. Factor 1 = pass-through.</summary>
    Public Class Decimator
        Private ReadOnly _factor As Integer
        Private ReadOnly _taps As Double()
        Private ReadOnly _hist As Double()
        Private _pos As Integer
        Private _phase As Integer

        Public Sub New(factor As Integer)
            _factor = Math.Max(1, factor)
            If _factor = 1 Then
                _taps = {1.0}
            Else
                Const M As Integer = 63
                _taps = New Double(M - 1) {}
                Dim fc = 0.9 * 0.5 / _factor
                Dim sum = 0.0
                For i = 0 To M - 1
                    Dim k = i - (M - 1) / 2.0
                    Dim sinc = If(k = 0, 2 * fc, Math.Sin(2 * Math.PI * fc * k) / (Math.PI * k))
                    Dim w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (M - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (M - 1))
                    _taps(i) = sinc * w
                    sum += _taps(i)
                Next
                For i = 0 To M - 1
                    _taps(i) /= sum
                Next
            End If
            _hist = New Double(_taps.Length - 1) {}
        End Sub

        ''' <summary>Push one input sample; True when an output sample is produced.</summary>
        Public Function Push(x As Double, ByRef y As Double) As Boolean
            _hist(_pos) = x
            _pos = (_pos + 1) Mod _hist.Length
            _phase += 1
            If _phase < _factor Then Return False
            _phase = 0
            Dim acc = 0.0
            Dim idx = _pos
            For i = 0 To _taps.Length - 1
                acc += _taps(i) * _hist(idx)
                idx += 1
                If idx = _hist.Length Then idx = 0
            Next
            y = acc
            Return True
        End Function
    End Class

End Namespace
