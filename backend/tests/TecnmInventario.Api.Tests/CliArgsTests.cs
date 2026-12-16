using TecnmCli;

namespace TecnmInventario.Api.Tests;

public class CliArgsTests
{
    [Theory]
    [InlineData("scheduled")]
    [InlineData("force")]
    [InlineData("full")]
    public void Banderas_de_respaldo(string flag)
    {
        var a = CliArgs.Parse(["backup", "run", "--" + flag]);
        Assert.True(a.Has(flag));
        Assert.Null(a.Get(flag));
        Assert.Throws<CliException>(() => CliArgs.Parse(["backup", "--" + flag + "=x"]));
    }

    [Theory]
    [InlineData("hora", "03:00")]
    [InlineData("dias", "L,M,X")]
    [InlineData("extra", "12:00,18:00")]
    [InlineData("diarios", "7")]
    [InlineData("semanales", "4")]
    [InlineData("mensuales", "6")]
    [InlineData("principal", @"D:\respaldos")]
    [InlineData("segundo", @"\\srv\r\tecnm")]
    [InlineData("cpu", "70")]
    [InlineData("posponer", "60")]
    [InlineData("prioridad", "baja")]
    public void Opciones_con_valor_de_backup_plan_set(string name, string value)
    {
        Assert.Equal(value, CliArgs.Parse(["backup", "plan", "set", "--" + name, value]).Get(name));
        Assert.Equal(value, CliArgs.Parse(["backup", "plan", "set", $"--{name}={value}"]).Get(name));
        Assert.Throws<CliException>(() => CliArgs.Parse(["backup", "plan", "set", "--" + name]));
    }

    [Fact]
    public void Corrida_programada_se_lee_completa()
    {
        var a = CliArgs.Parse(["backup", "run", "--scheduled"]);
        Assert.Equal("backup", a.Command);
        Assert.Equal("run", a.Sub);
        Assert.True(a.Has("scheduled"));
    }
}
