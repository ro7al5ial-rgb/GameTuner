using GameTuner.Core.Cpu;

namespace GameTuner.Core.Tests;

public class ShaderQuietTests
{
    private static ShaderPhaseSample S(string n, double cpu, double gpu) => new(n, cpu, gpu);

    [Fact]
    public void Detector_EntersAfterSustainedHeavyCpuWithIdleGpu()
    {
        var d = new ShaderPhaseDetector();
        Assert.Equal(ShaderPhaseTransition.None, d.Update([S("game", 80, 2)]));
        Assert.Equal(ShaderPhaseTransition.None, d.Update([S("game", 85, 3)]));
        Assert.Equal(ShaderPhaseTransition.Entered, d.Update([S("game", 90, 1)]));
        Assert.Equal("game", d.ActiveProcess);
    }

    [Fact]
    public void Detector_IgnoresHeavyCpuWhileRendering()
    {
        var d = new ShaderPhaseDetector();
        for (int i = 0; i < 10; i++)
            Assert.Equal(ShaderPhaseTransition.None, d.Update([S("game", 70, 90)]));
        Assert.False(d.IsActive);
    }

    [Fact]
    public void Detector_StreakResetsWhenLoadDrops()
    {
        var d = new ShaderPhaseDetector();
        d.Update([S("game", 80, 2)]);
        d.Update([S("game", 80, 2)]);
        d.Update([S("game", 10, 2)]);
        Assert.Equal(ShaderPhaseTransition.None, d.Update([S("game", 80, 2)]));
        Assert.False(d.IsActive);
    }

    [Fact]
    public void Detector_ExitsImmediatelyWhenGameplayStarts()
    {
        var d = new ShaderPhaseDetector();
        for (int i = 0; i < 3; i++) d.Update([S("game", 90, 1)]);
        Assert.True(d.IsActive);
        Assert.Equal(ShaderPhaseTransition.ExitedGameplay, d.Update([S("game", 60, 70)]));
        Assert.False(d.IsActive);
    }

    [Fact]
    public void Detector_ExitsAfterCpuCalmsAndMinHold()
    {
        var d = new ShaderPhaseDetector();
        for (int i = 0; i < 3; i++) d.Update([S("game", 90, 1)]);
        var results = new List<ShaderPhaseTransition>();
        for (int i = 0; i < 5; i++) results.Add(d.Update([S("game", 5, 1)]));
        Assert.Contains(ShaderPhaseTransition.ExitedCalm, results);
        Assert.False(d.IsActive);
    }

    [Fact]
    public void Detector_ExitsWhenProcessCloses()
    {
        var d = new ShaderPhaseDetector();
        for (int i = 0; i < 3; i++) d.Update([S("game", 90, 1)]);
        Assert.Equal(ShaderPhaseTransition.ExitedProcessGone, d.Update([S("other", 5, 0)]));
    }

    [Fact]
    public void CpuSettings_PersistShaderQuietOptions()
    {
        using var tmp = new TempDir();
        var svc = new CpuSettingsService(tmp.Path);
        var s = svc.Load();
        Assert.True(s.ShaderQuietEnabled);
        Assert.Equal(85, s.ShaderQuietMaxProcessorPercent);
        s.ShaderQuietAnyApp = true;
        svc.Save(s);
        Assert.True(svc.Load().ShaderQuietAnyApp);
    }

    [Fact]
    public void BoostControl_ReadsActivePlanMaxState()
    {
        var g = CpuShieldService.GetActivePowerSchemeGuid();
        Assert.NotNull(g);
        var st = ProcessorBoostControl.ReadMaxState(g!.Value);
        Assert.NotNull(st);
        Assert.InRange(st!.Value.Ac, 0u, 100u);
    }

    [Fact]
    public void BoostControl_RecoverWithoutRecordIsNoOp()
    {
        using var tmp = new TempDir();
        Assert.False(new ProcessorBoostControl(tmp.Path).RecoverAfterCrash());
    }
}
