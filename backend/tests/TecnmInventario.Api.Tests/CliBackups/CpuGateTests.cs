using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

public class CpuGateTests
{
    [Fact]
    public void WaitForQuiet_pospone_y_luego_corre()
    {
        var samples = new Queue<double?>(new double?[] { 95.0, 95.0, 50.0 });
        var sleeps = new List<TimeSpan>();
        var ok = CpuGate.WaitForQuiet(new ResourcePolicy("baja", 70, 60),
            () => samples.Dequeue(), sleeps.Add, out var last);
        Assert.True(ok);
        Assert.Equal(2, sleeps.Count);
        Assert.All(sleeps, s => Assert.Equal(TimeSpan.FromMinutes(10), s));
        Assert.Equal(50.0, last);
    }

    [Fact]
    public void WaitForQuiet_corre_al_llegar_al_maximo()
    {
        var sleeps = new List<TimeSpan>();
        var ok = CpuGate.WaitForQuiet(new ResourcePolicy("baja", 70, 60),
            () => 95.0, sleeps.Add, out _);
        Assert.True(ok);
        Assert.Equal(6, sleeps.Count);
    }

    [Fact]
    public void WaitForQuiet_sin_limite_no_muestrea()
    {
        var called = false;
        var ok = CpuGate.WaitForQuiet(new ResourcePolicy("sin-limite", 70, 60),
            () => { called = true; return 99.0; }, _ => { }, out _);
        Assert.True(ok);
        Assert.False(called);
    }

    [Fact]
    public void WaitForQuiet_lectura_null_no_espera()
    {
        var sleeps = 0;
        var ok = CpuGate.WaitForQuiet(new ResourcePolicy("baja", 70, 60),
            () => null, _ => sleeps++, out var last);
        Assert.True(ok);
        Assert.Equal(0, sleeps);
        Assert.Null(last);
    }
}
