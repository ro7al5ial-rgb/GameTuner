using GameTuner.Core.Analysis;
using GameTuner.Core.Games;
using GameTuner.Core.Hardware;

namespace GameTuner.Core.Tests;

public class TiererTests
{
    private static HardwareInfo Rtx5080At4k() => new(
        new GpuInfo("NVIDIA GeForce RTX 5080", "NVIDIA", 16L << 30, null, 162, true, false,
            new GpuFeatures("Blackwell", "DLSS", "DLAA", "DLSS MFG", 4, true, true, false)),
        new CpuInfo("CPU", 8, 16, 5000, 100, true), 32L << 30, 6000,
        new DisplayInfo(3840, 2160, 144), new WindowsGamingInfo(true, true), 100, "", "", []);

    private static StoreInfo Store(double? gb) => new(427410, "game", "Abiotic Factor", 2025,
        "GeForce RTX 3070 or AMD Radeon RX 6700 XT or better", "GeForce GTX 1660 or AMD Radeon RX 5600 XT", [], gb);

    [Fact]
    public void Small_game_with_a_generous_recommended_gpu_is_light_on_a_strong_pc()
    {
        var t = Tierer.Evaluate(Rtx5080At4k(), HardwareDatabase.Load(), Store(10), null);
        Assert.Equal(Tier.Light, t.Tier);
    }

    [Fact]
    public void Big_game_with_the_same_recommended_gpu_still_uses_it()
    {
        var t = Tierer.Evaluate(Rtx5080At4k(), HardwareDatabase.Load(), Store(90), null);
        Assert.Equal(Tier.VeryHeavy, t.Tier);
    }
}
