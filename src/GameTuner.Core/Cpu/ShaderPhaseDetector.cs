namespace GameTuner.Core.Cpu;

/// <summary>One process sample for the shader-phase detector (CPU is % of the whole CPU, GPU is 3D engine %).</summary>
public readonly record struct ShaderPhaseSample(string ProcessName, double CpuPercent, double Gpu3DPercent);

public enum ShaderPhaseTransition
{
    None,
    Entered,
    ExitedGameplay,
    ExitedCalm,
    ExitedProcessGone
}

/// <summary>
/// Pure state machine that recognises the "shader compilation" fingerprint:
/// heavy CPU work by one process while its GPU 3D engine is nearly idle (nothing rendered yet).
/// Leaves the phase as soon as real rendering starts (GPU rises) or the CPU load settles.
/// Fed one batch of samples per tick (the app ticks every ~2 s).
/// </summary>
public sealed class ShaderPhaseDetector
{
    public double EnterCpuPercent { get; set; } = 40;
    public double MaxGpuWhileCompiling { get; set; } = 20;
    public double GameplayGpuPercent { get; set; } = 35;
    public double CalmCpuPercent { get; set; } = 20;
    public int EnterTicks { get; set; } = 3;
    public int CalmTicks { get; set; } = 3;
    public int MinHoldTicks { get; set; } = 4;

    private string? _candidate;
    private int _candidateStreak;
    private int _heldTicks;
    private int _calmStreak;

    public string? ActiveProcess { get; private set; }
    public bool IsActive => ActiveProcess != null;

    public void Reset()
    {
        ActiveProcess = null;
        _candidate = null;
        _candidateStreak = _heldTicks = _calmStreak = 0;
    }

    public ShaderPhaseTransition Update(IReadOnlyCollection<ShaderPhaseSample> samples)
    {
        if (ActiveProcess == null)
        {
            ShaderPhaseSample? best = null;
            foreach (var s in samples)
            {
                if (s.CpuPercent >= EnterCpuPercent && s.Gpu3DPercent < MaxGpuWhileCompiling &&
                    (best == null || s.CpuPercent > best.Value.CpuPercent))
                    best = s;
            }

            if (best == null)
            {
                _candidate = null;
                _candidateStreak = 0;
                return ShaderPhaseTransition.None;
            }

            if (string.Equals(_candidate, best.Value.ProcessName, StringComparison.OrdinalIgnoreCase))
                _candidateStreak++;
            else
            {
                _candidate = best.Value.ProcessName;
                _candidateStreak = 1;
            }

            if (_candidateStreak < EnterTicks) return ShaderPhaseTransition.None;

            ActiveProcess = _candidate;
            _candidate = null;
            _candidateStreak = _heldTicks = _calmStreak = 0;
            return ShaderPhaseTransition.Entered;
        }

        ShaderPhaseSample? cur = null;
        foreach (var s in samples)
            if (s.ProcessName.Equals(ActiveProcess, StringComparison.OrdinalIgnoreCase)) { cur = s; break; }

        if (cur == null)
        {
            Reset();
            return ShaderPhaseTransition.ExitedProcessGone;
        }

        _heldTicks++;

        // Real rendering started: give full power back immediately.
        if (cur.Value.Gpu3DPercent >= GameplayGpuPercent)
        {
            Reset();
            return ShaderPhaseTransition.ExitedGameplay;
        }

        _calmStreak = cur.Value.CpuPercent < CalmCpuPercent ? _calmStreak + 1 : 0;
        if (_heldTicks >= MinHoldTicks && _calmStreak >= CalmTicks)
        {
            Reset();
            return ShaderPhaseTransition.ExitedCalm;
        }

        return ShaderPhaseTransition.None;
    }
}
