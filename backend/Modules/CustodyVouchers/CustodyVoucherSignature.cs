using System.Buffers.Binary;
using System.IO.Compression;

namespace TecnmInventario.Api.Modules.CustodyVouchers;

/// <summary>
/// Firma dibujada: base64 de un PNG real (por su firma de bytes), ≤ <see cref="MaxBytes"/>, de tamaño
/// razonable y con al menos un píxel con datos (un lienzo transparente vacío se rechaza).
/// </summary>
public static class CustodyVoucherSignature
{
    public const int MaxBytes = 1024 * 1024;
    private const int MaxSide = 4000;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <returns>Null si es válida (con los bytes en <paramref name="png"/>); si no, el motivo.</returns>
    public static string? Validate(string? base64, out byte[] png)
    {
        png = [];
        if (string.IsNullOrWhiteSpace(base64))
        {
            return "La firma está vacía.";
        }

        // Tamaño antes de decodificar: base64 ocupa 4/3 de los bytes.
        if (base64.Length > (MaxBytes / 3 + 1) * 4)
        {
            return "La firma es demasiado grande.";
        }

        try
        {
            png = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return "La firma no es una imagen válida.";
        }

        if (png.Length > MaxBytes)
        {
            return "La firma es demasiado grande.";
        }

        if (!png.AsSpan().StartsWith(PngSignature))
        {
            return "La firma debe ser una imagen PNG.";
        }

        try
        {
            return HasInk(png) ? null : "La firma está vacía: dibuja tu firma antes de enviarla.";
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return "La firma no es una imagen PNG válida.";
        }
    }

    /// <summary>
    /// Inflate de IDAT y busca un byte distinto de cero fuera del byte de filtro de cada fila: un lienzo
    /// totalmente transparente (todo 0) da residuos 0 con cualquier filtro PNG.
    /// shortcut: un fondo opaco uniforme también cuenta como "con tinta"; el lienzo del frontend es transparente.
    /// </summary>
    private static bool HasInk(byte[] png)
    {
        int width = 0, height = 0, bitDepth = 0, colorType = 0;
        using var idat = new MemoryStream();
        var pos = PngSignature.Length;
        while (pos + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            if (length < 0 || pos + 12 + length > png.Length)
            {
                throw new InvalidDataException("Fragmento PNG truncado.");
            }

            var data = png.AsSpan(pos + 8, length);
            if (type == "IHDR")
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                bitDepth = data[8];
                colorType = data[9];
            }
            else if (type == "IDAT")
            {
                idat.Write(data);
            }
            else if (type == "IEND")
            {
                break;
            }

            pos += 12 + length;
        }

        var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide || channels == 0 || bitDepth is not (1 or 2 or 4 or 8 or 16))
        {
            throw new InvalidDataException("Encabezado PNG no soportado.");
        }

        var rowBytes = (width * channels * bitDepth + 7) / 8;
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        var row = new byte[1 + rowBytes];
        for (var y = 0; y < height; y++)
        {
            z.ReadExactly(row);
            if (row.AsSpan(1).IndexOfAnyExcept((byte)0) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
