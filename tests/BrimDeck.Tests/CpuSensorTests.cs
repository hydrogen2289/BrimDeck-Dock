using BrimDeck.Core;

// The processor's own sensors as the sensor service decodes them, the reply it sends BrimDeck, and hardware monitor bridges.
internal static class CpuSensorTests
{
    public static void Run(Action<string, bool> check)
    {
        Report(check);
        Intel(check);
        Amd(check);
        Energy(check);
        Bridges(check);
    }

    private static void Report(Action<string, bool> check)
    {
        var report = new SensorReport(SensorStatus.Ok)
        {
            Processor = "AMD Ryzen 7 7800X3D 8-Core Processor", Package = 61.25, Cores = [58.5, 60.125], CoresAreCcds = true, PackageWatts = 44.8, MemoryWatts = 3.2
        };
        var read = SensorReport.Parse(report.Format());
        check("Sensors: reply round-trips and unavailable status preserves reason",
            read is { Status: SensorStatus.Ok, Version: SensorReport.CurrentVersion, Package: 61.25, PackageWatts: 44.8, MemoryWatts: 3.2, CoresAreCcds: true, CoresWatts: null }
            && read.Cores.SequenceEqual([58.5, 60.125]) && read.Processor == report.Processor
            && SensorReport.Parse(new SensorReport(SensorStatus.NoDriver).Format()) is { Status: SensorStatus.NoDriver, Package: null, Cores.Count: 0 });
        check("Sensors: unknown keys are skipped and malformed replies return null",
            SensorReport.Parse("version=2\nstatus=Ok\nfuture=1\npackage=50\n") is { Version: 2, Package: 50 }
            && SensorReport.Parse("") is null && SensorReport.Parse("status=Ok\n") is null && SensorReport.Parse("version=1\nstatus=Bogus\n") is null);
    }

    private static void Intel(Action<string, bool> check)
    {
        check("Sensors: Intel TjMax, temperature readout, energy unit, and CPUID family/model",
            CpuSensorMath.IntelTjMax(100UL << 16) == 100 && CpuSensorMath.IntelTjMax(0) is null
            && CpuSensorMath.IntelTemperature(0x80000000UL | 38UL << 16, 100) == 62 && CpuSensorMath.IntelTemperature(38UL << 16, 100) is null
            && CpuSensorMath.EnergyUnit(0xA0E03) == 1.0 / (1 << 14)
            && CpuSensorMath.FamilyModel(0x906A3) == (6, 0x9A) && CpuSensorMath.FamilyModel(0xA60F12) == (0x19, 0x61) && CpuSensorMath.FamilyModel(0xB40F40) == (0x1A, 0x44));
    }

    private static void Amd(Action<string, bool> check)
    {
        check("Sensors: AMD Zen Tctl, early Tctl offsets, CCD register layout, and CCD temperature",
            CpuSensorMath.ZenTctl(490u << 21) == 61.25 && CpuSensorMath.ZenTctl(490u << 21 | 0x80000) == 12.25 && CpuSensorMath.ZenTctl(490u << 21 | 0x30000) == 12.25
            && CpuSensorMath.TctlOffset(0x17, "AMD Ryzen 7 1800X Eight-Core Processor") == 20 && CpuSensorMath.TctlOffset(0x17, "AMD Ryzen 7 2700X Eight-Core Processor") == 10
            && CpuSensorMath.TctlOffset(0x19, "AMD Ryzen 7 1800X") == 0 && CpuSensorMath.TctlOffset(0x17, "AMD Ryzen 5 3600 6-Core Processor") == 0
            && CpuSensorMath.ZenCcds(0x17, 0x71) == (0x154, 8) && CpuSensorMath.ZenCcds(0x19, 0x61) == (0x308, 8) && CpuSensorMath.ZenCcds(0x19, 0x11) == (0x300, 12)
            && CpuSensorMath.ZenCcds(0x1A, 0x44) == (0x308, 8) && CpuSensorMath.ZenCcds(0x1A, 0x02) == (0x1F0, 16) && CpuSensorMath.ZenCcds(0x17, 0x90) is null
            && CpuSensorMath.ZenCcd(860 | 0x800) == 58.5 && CpuSensorMath.ZenCcd(860) is null && CpuSensorMath.ZenCcd(uint.MaxValue) is null);
    }

    private static void Energy(Action<string, bool> check)
    {
        double unit = 1.0 / (1 << 14);
        var meter = new EnergyMeter();
        check("Sensors: 32-bit energy counter wrap and EnergyMeter baseline/delta/stalled-clock",
            CpuSensorMath.Joules(uint.MaxValue - 16383, 16384, unit) == 2
            && meter.Watts(1000, unit, 10) is null
            && meter.Watts(1000 + 16384 * 30, unit, 12) == 15
            && meter.Watts(1000 + 16384 * 40, unit, 12) is null);
    }

    private static void Bridges(Action<string, bool> check)
    {
        var hwInfo = MonitorBridges.Cpu([
            new BridgeSensor("CPU [#0]: Intel Core i7-12700H: DTS", "Core Max", BridgeReading.Temperature, 71),
            new BridgeSensor("CPU [#0]: Intel Core i7-12700H: DTS", "CPU Package", BridgeReading.Temperature, 68),
            new BridgeSensor("CPU [#0]: Intel Core i7-12700H: Enhanced", "CPU Package Power", BridgeReading.Power, 42.5),
            new BridgeSensor("GPU [#0]: NVIDIA GeForce RTX 3070 Ti Laptop GPU", "GPU Temperature", BridgeReading.Temperature, 55)]);
        var libre = MonitorBridges.Cpu([
            new BridgeSensor("/amdcpu/0/temperature/2", "Core (Tctl/Tdie)", BridgeReading.Temperature, 63.5),
            new BridgeSensor("/amdcpu/0/power/0", "Package", BridgeReading.Power, 88),
            new BridgeSensor("/gpu-nvidia/0/temperature/0", "GPU Core", BridgeReading.Temperature, 50)]);
        check("Sensors: HWiNFO and LibreHardwareMonitor bridges extract CPU temp/power and ignore non-CPU or zero values",
            hwInfo == (68, 42.5) && libre == (63.5, 88)
            && MonitorBridges.Cpu([new BridgeSensor("/gpu-nvidia/0/temperature/0", "GPU Core", BridgeReading.Temperature, 50),
                new BridgeSensor("CPU [#0]: Intel: DTS", "CPU Package", BridgeReading.Temperature, 0)]) == (null, null));
    }
}
