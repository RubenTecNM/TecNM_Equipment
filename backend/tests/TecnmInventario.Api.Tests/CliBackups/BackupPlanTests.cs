using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

public class BackupPlanTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static DateTimeOffset At(int y, int m, int d, int h, int min) => new(y, m, d, h, min, 0, TimeSpan.Zero);
    private static IReadOnlyList<BackupJob> Due(BackupPlan p, BackupState s, DateTimeOffset now, TimeZoneInfo? tz = null) =>
        BackupPlan.Due(p, s, now, tz ?? Utc);
    private static BackupState Last(DateTimeOffset? point) => new(point, At(2026, 12, 13, 4, 1), At(2026, 12, 13, 4, 31), false);

    [Fact]
    public void Default_coincide_con_el_spec()
    {
        var d = BackupPlan.Default;
        Assert.True(d.Activo);
        Assert.Equal(new TimeOnly(2, 0), d.Nocturno.Hora);
        Assert.Equal(7, d.Nocturno.Dias.Count);
        Assert.Empty(d.PuntosExtra);
        Assert.Equal(new RetentionPolicy(48, 7, 4, 6), d.Retencion);
        Assert.Equal(new Destinations("database/backups", null, 2), d.Destinos);
        Assert.Equal(new WeeklySlot(DayOfWeek.Sunday, new TimeOnly(4, 0)), d.VerificacionCompleta);
        Assert.Equal(new WeeklySlot(DayOfWeek.Sunday, new TimeOnly(4, 30)), d.PruebaRestauracion);
        Assert.Equal(new ResourcePolicy("baja", 70, 60), d.Recursos);
        Assert.Empty(d.Validate());
    }

    [Fact]
    public void Json_ida_y_vuelta()
    {
        var p = BackupPlan.Default with
        {
            Nocturno = new Schedule(new TimeOnly(3, 15), new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Wednesday }),
            PuntosExtra = [new TimeOnly(13, 0)],
            Destinos = new Destinations("D:/r", "E:/r", 3),
        };
        var json = p.ToJson();
        Assert.Contains("\"hora\": \"03:15\"", json);
        Assert.Contains("\"X\"", json);
        var back = BackupPlan.FromJson(json);
        Assert.Equal(p.Nocturno.Hora, back.Nocturno.Hora);
        Assert.True(p.Nocturno.Dias.SetEquals(back.Nocturno.Dias));
        Assert.Equal(p.PuntosExtra, back.PuntosExtra);
        Assert.Equal(p.Destinos, back.Destinos);
        Assert.Equal(p.Retencion, back.Retencion);
        Assert.Equal(p.VerificacionCompleta, back.VerificacionCompleta);
        Assert.Equal(p.Recursos, back.Recursos);

        var path = Path.Combine(Path.GetTempPath(), "plan-" + Guid.NewGuid().ToString("N"), "respaldos.json");
        try { p.Save(path); Assert.Equal("E:/r", BackupPlan.Load(path).Destinos.Segundo); }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Load_sin_archivo_da_Default() =>
        Assert.Same(BackupPlan.Default, BackupPlan.Load(Path.Combine(Path.GetTempPath(), "no-existe-" + Guid.NewGuid().ToString("N"))));

    [Theory]
    [InlineData("{\"nocturno\":{\"hora\":\"25:00\"}}", "nocturno.hora")]
    [InlineData("{\"nocturno\":{\"dias\":[\"Z\"]}}", "nocturno.dias")]
    [InlineData("{\"retencion\":{\"diarios\":\"x\"}}", "retencion.diarios")]
    [InlineData("{\"recursos\":{\"cpuUmbralPct\":5}}", "10 y 100")]
    public void Load_invalido_nombra_el_campo(string json, string campo)
    {
        var ex = Assert.Throws<CliException>(() => BackupPlan.FromJson(json));
        Assert.Equal("BACKUP_PLAN_INVALID", ex.Code);
        Assert.Contains(campo, ex.Message);
    }

    [Fact]
    public void Due_corre_el_nocturno_una_vez()
    {
        var p = BackupPlan.Default;
        Assert.Equal([BackupJob.Point, BackupJob.Collect], Due(p, Last(At(2026, 12, 13, 2, 0)), At(2026, 12, 14, 2, 5)));
        Assert.Empty(Due(p, Last(At(2026, 12, 14, 2, 1)), At(2026, 12, 14, 2, 5)));
    }

    [Fact]
    public void Due_recupera_hora_perdida() =>
        Assert.Equal([BackupJob.Point, BackupJob.Collect], Due(BackupPlan.Default, Last(At(2026, 12, 11, 2, 0)), At(2026, 12, 14, 9, 0)));

    [Fact]
    public void Due_respeta_dias()
    {
        var p = BackupPlan.Default with { Nocturno = new Schedule(new TimeOnly(2, 0), new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday }) };
        // viernes 11 02:00 fue el último punto; sábado 12 02:05 no toca
        Assert.DoesNotContain(BackupJob.Point, Due(p, Last(At(2026, 12, 11, 2, 0)), At(2026, 12, 12, 2, 5)));
    }

    [Fact]
    public void Due_cambio_de_horario()
    {
        // Zona UTC-6 que adelanta 1 h el 8-mar-2026 a las 02:00 (02:00-03:00 no existe).
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 8),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1));
        var tz = TimeZoneInfo.CreateCustomTimeZone("T", TimeSpan.FromHours(-6), "T", "T", "TD", [rule]);
        var p = BackupPlan.Default with { Nocturno = new Schedule(new TimeOnly(2, 30), BackupPlan.Default.Nocturno.Dias) };
        var ayer = new DateTimeOffset(2026, 3, 7, 2, 30, 0, TimeSpan.FromHours(-6));
        var now = new DateTimeOffset(2026, 3, 8, 3, 5, 0, TimeSpan.FromHours(-6)); // ya en horario de verano (UTC-5)
        Assert.Single(Due(p, Last(ayer), now, tz), BackupJob.Point);
        // tras correr una vez, no vuelve a tocar
        Assert.Empty(Due(p, Last(now), now.AddMinutes(30), tz));

        // Regreso al horario normal: 1:30 se repite; corre solo una vez.
        var p2 = BackupPlan.Default with { Nocturno = new Schedule(new TimeOnly(1, 30), BackupPlan.Default.Nocturno.Dias) };
        var primera = new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-5));
        var segunda = new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-6));
        Assert.DoesNotContain(BackupJob.Point, Due(p2, Last(primera.AddMinutes(1)), segunda.AddMinutes(5), tz));
    }

    [Fact]
    public void Due_verificacion_y_prueba_semanales()
    {
        var p = BackupPlan.Default;
        var s = new BackupState(At(2026, 12, 14, 2, 1), At(2026, 12, 6, 4, 1), At(2026, 12, 6, 4, 31), false);
        var domingo = At(2026, 12, 13, 4, 5); // 2026-12-13 es domingo
        s = s with { LastPointAttempt = At(2026, 12, 13, 2, 1) };
        var a = Due(p, s, domingo);
        Assert.Contains(BackupJob.Verify, a);
        Assert.DoesNotContain(BackupJob.TestRestore, a);
        Assert.Contains(BackupJob.TestRestore, Due(p, s, At(2026, 12, 13, 4, 35)));
        Assert.DoesNotContain(BackupJob.Verify, Due(p, s with { LastVerify = At(2026, 12, 13, 4, 6) }, At(2026, 12, 13, 4, 35)));
    }

    [Fact]
    public void Due_sync_e_inactivo()
    {
        var s = Last(At(2026, 12, 14, 2, 1)) with { SyncPending = true };
        var now = At(2026, 12, 14, 9, 0);
        Assert.Empty(Due(BackupPlan.Default, s, now));
        var p = BackupPlan.Default with { Destinos = new Destinations("a", "b", 2) };
        Assert.Equal([BackupJob.Sync], Due(p, s, now));
        Assert.Empty(Due(p with { Activo = false }, s, now));
    }

    [Fact]
    public void Validate_rechaza_segundo_igual_a_principal()
    {
        var p = BackupPlan.Default with { Destinos = new Destinations("D:/r/", "d:\\r", 2) };
        Assert.Contains(p.Validate(), m => m.Contains("segundo destino"));
        Assert.Contains((BackupPlan.Default with { Nocturno = new Schedule(new TimeOnly(2, 0), new HashSet<DayOfWeek>()) }).Validate(), m => m.Contains("día"));
    }
}
