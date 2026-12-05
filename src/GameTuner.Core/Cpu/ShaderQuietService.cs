using GameTuner.Core.Memory;

namespace GameTuner.Core.Cpu;

public sealed class ShaderQuietStatus
{
    public bool Enabled { get; init; }
    public bool Active { get; init; }
    public string? ProcessName { get; init; }
    public bool GpuCountersAvailable { get; init; }
    public string Summary { get; init; } = string.Empty;
    /// <summary>Live load of the compiling game (whole-CPU % and GPU 3D %) while Active.</summary>
    public double CpuPercent { get; init; }
    public double GpuPercent { get; init; }
    public DateTime? ActiveSince { get; init; }
    public TimeSpan Elapsed => ActiveSince is { } t ? DateTime.Now - t : TimeSpan.Zero;
}

public sealed record ShaderQuietTickResult(ShaderPhaseTransition Transition, string? ProcessName, ShaderQuietStatus Status);

/// <summary>
/// "Quiet shader build": spots the shader-compilation phase of a game (heavy CPU, idle GPU)
/// and turns CPU turbo off only for that phase, then gives full power back the moment the game renders.
/// Read-only detection (performance counters) + official power-plan API = anti-cheat safe.
/// </summary>
public sealed class ShaderQuietService : IDisposable
{
    /// <summary>Helper processes that compile shaders for games (Steam's Vulkan pre-caching).</summary>
    public static readonly HashSet<string> KnownShaderHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "fossilize_replay"
    };

    private readonly GpuEngineMonitor _gpu = new();
    private readonly ShaderPhaseDetector _detector = new();
    private readonly ProcessorBoostControl _boost;
    private bool _enabled = true;
    private DateTime? _activeSince;
    private double _liveCpu, _liveGpu;

    public ShaderQuietService(string dataDir)
    {
        _boost = new ProcessorBoostControl(dataDir);
    }

    /// <summary>Undo any turbo cap left behind by a crash. Call once at startup.</summary>
    public bool RecoverAfterCrash() => _boost.RecoverAfterCrash();

    public ShaderQuietStatus GetStatus()
    {
        string? proc = _detector.ActiveProcess;
        string summary = !_enabled
            ? L.T("🔇 هدوء الشيدرز متوقف", "🔇 Quiet shader build is off")
            : !_gpu.Available
                ? L.T("🔇 هدوء الشيدرز: عدادات كرت الشاشة غير متوفرة", "🔇 Quiet shader build: GPU counters unavailable")
                : proc != null
                    ? L.T($"🔇 يبني الشيدرز الآن ({proc}): التيربو مطفأ مؤقتاً لتقليل الحرارة والإزعاج",
                          $"🔇 Building shaders now ({proc}): turbo paused to cut heat and fan noise")
                    : L.T("🔇 هدوء الشيدرز جاهز: يطفئ التيربو تلقائياً وقت بناء الشيدرز",
                          "🔇 Quiet shader build ready: pauses turbo automatically while shaders compile");
        return new ShaderQuietStatus
        {
            Enabled = _enabled,
            Active = proc != null,
            ProcessName = proc,
            GpuCountersAvailable = _gpu.Available,
            Summary = summary,
            CpuPercent = proc != null ? _liveCpu : 0,
            GpuPercent = proc != null ? _liveGpu : 0,
            ActiveSince = proc != null ? _activeSince : null
        };
    }

    /// <summary>
    /// Feed one CPU snapshot (the app ticks every ~2 s). <paramref name="isGameProcess"/> decides which
    /// processes count as games when <see cref="CpuSettings.ShaderQuietAnyApp"/> is off.
    /// </summary>
    public ShaderQuietTickResult Tick(CpuSnapshot snap, CpuSettings settings, Func<string, bool> isGameProcess)
    {
        if (!settings.ShaderQuietEnabled)
        {
            if (_enabled) Disable();
            return new(ShaderPhaseTransition.None, null, GetStatus());
        }
        _enabled = true;

        var gpuByPid = _gpu.Sample3DUsageByPid();
        var samples = new List<ShaderPhaseSample>();
        foreach (var p in snap.TopProcesses)
        {
            if (p.IsProtected || p.IsExcluded) continue;
            bool counts = p.IsGame || KnownShaderHelpers.Contains(p.ProcessName) || isGameProcess(p.ProcessName) || settings.ShaderQuietAnyApp;
            if (!counts) continue;
            double gpu = p.ProcessIds.Sum(pid => gpuByPid.GetValueOrDefault(pid));
            samples.Add(new ShaderPhaseSample(p.ProcessName, p.CpuPercent, Math.Min(100, gpu)));
        }

        // Without GPU counters we cannot tell compiling from playing: stay hands-off.
        if (!_gpu.Available)
        {
            if (_boost.IsCapped) _boost.Restore();
            _detector.Reset();
            return new(ShaderPhaseTransition.None, null, GetStatus());
        }

        string? before = _detector.ActiveProcess;
        var transition = _detector.Update(samples);

        if (transition == ShaderPhaseTransition.Entered)
        {
            if (!_boost.Cap(settings.ShaderQuietMaxProcessorPercent))
            {
                _detector.Reset(); // could not change the plan: don't pretend we did
                transition = ShaderPhaseTransition.None;
            }
        }
        else if (_detector.IsActive)
        {
            _boost.Cap(settings.ShaderQuietMaxProcessorPercent); // re-cap if another feature switched plans
        }
        else if (transition != ShaderPhaseTransition.None)
        {
            _boost.Restore();
        }

        if (transition == ShaderPhaseTransition.Entered) _activeSince = DateTime.Now;
        if (_detector.ActiveProcess is { } act)
        {
            foreach (var s in samples)
                if (s.ProcessName.Equals(act, StringComparison.OrdinalIgnoreCase)) { _liveCpu = s.CpuPercent; _liveGpu = s.Gpu3DPercent; break; }
        }
        else _activeSince = null;

        string? proc = transition == ShaderPhaseTransition.Entered ? _detector.ActiveProcess : before;
        return new(transition, proc, GetStatus());
    }

    public void Enable() => _enabled = true;

    /// <summary>User changed the quiet level while a shader build is running: re-cap at the new level.</summary>
    public void ApplyLevelNow(int maxPercent)
    {
        if (!_detector.IsActive) return;
        _boost.Restore();
        _boost.Cap(maxPercent);
    }

    public void Disable()
    {
        _enabled = false;
        _detector.Reset();
        _boost.Restore();
    }

    public void RestoreOnExit()
    {
        try { _detector.Reset(); _boost.Restore(); } catch { }
    }

    public void Dispose()
    {
        RestoreOnExit();
        _gpu.Dispose();
    }
}
