using System.Text;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

[Collection("AtomicFilesFault")]
public sealed class AtomicFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-atomic-" + Guid.NewGuid().ToString("N"));
    private string Tmp => Path.Combine(_root, ".tmp");

    public AtomicFilesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        Directory.Delete(_root, true);
    }

    private static MemoryStream Data(string s = "contenido") => new(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void Stage_calcula_hash_y_bytes()
    {
        var f = AtomicFiles.Stage(Tmp, Data());
        Assert.Equal(AtomicFiles.Sha256Hex(Data()), f.Sha256);
        Assert.Equal(9, f.Bytes);
        Assert.Equal(f.Sha256, f.Sha256.ToLowerInvariant());
        Assert.True(File.Exists(f.TmpPath));
    }

    [Fact]
    public void Publish_no_deja_archivo_final_si_el_temporal_se_daño()
    {
        var f = AtomicFiles.Stage(Tmp, Data());
        var bytes = File.ReadAllBytes(f.TmpPath);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(f.TmpPath, bytes);
        var final = Path.Combine(_root, "puntos", "x", "base.dump");

        Assert.Throws<InvalidDataException>(() => AtomicFiles.Publish(f, final));
        Assert.False(File.Exists(final));
    }

    [Fact]
    public void Publish_cortado_antes_de_mover_no_deja_final()
    {
        var f = AtomicFiles.Stage(Tmp, Data());
        var final = Path.Combine(_root, "almacen", "ab", "x");
        AtomicFiles.Fault = s => { if (s == "publish:before-move") throw new IOException("corte"); };

        Assert.Throws<IOException>(() => AtomicFiles.Publish(f, final));
        Assert.False(File.Exists(final));
        Assert.True(File.Exists(f.TmpPath));
    }

    [Fact]
    public void Publish_idempotente()
    {
        var final = Path.Combine(_root, "almacen", "ab", "x");
        AtomicFiles.Publish(AtomicFiles.Stage(Tmp, Data()), final);
        var second = AtomicFiles.Stage(Tmp, Data());
        AtomicFiles.Publish(second, final);

        Assert.Equal("contenido", File.ReadAllText(final));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(final)!));
        Assert.False(File.Exists(second.TmpPath));
    }

    [Fact]
    public void WriteTextAtomic_sobrescribe_y_no_deja_temporales()
    {
        var p = Path.Combine(_root, "sub", "indice.json");
        AtomicFiles.WriteTextAtomic(p, "uno");
        AtomicFiles.WriteTextAtomic(p, "dos");
        Assert.Equal("dos", File.ReadAllText(p));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(p)!));
    }

    /// <summary>Entrega unos bytes y luego falla, como un sector ilegible a mitad de la lectura.</summary>
    private sealed class BrokenStream() : MemoryStream(new byte[100_000])
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            Position > 0 ? throw new EndOfStreamException("sector ilegible") : base.Read(buffer, offset, count);
    }

    [Fact]
    public void Stage_que_falla_no_deja_temporal()
    {
        Assert.Throws<EndOfStreamException>(() => AtomicFiles.Stage(Tmp, new BrokenStream()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Tmp));

        AtomicFiles.Fault = s => { if (s == "stage") throw new InvalidOperationException("corte"); };
        Assert.Throws<InvalidOperationException>(() => AtomicFiles.Stage(Tmp, Data()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Tmp));
    }
}
