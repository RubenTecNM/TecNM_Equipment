namespace TecnmInventario.Api.Common.Domain;

/// <summary>Estados del vale de resguardo (custody_vouchers.status). specs/vale-resguardo.design.md</summary>
public static class CustodyVoucherStatusCodes
{
    public const string Pendiente = "PENDIENTE";
    public const string Firmado = "FIRMADO";
    public const string Cerrado = "CERRADO";
    public const string Cancelado = "CANCELADO";
}

/// <summary>Por qué se generó el vale (custody_vouchers.reason).</summary>
public static class CustodyVoucherReasonCodes
{
    public const string Asignacion = "ASIGNACION";
    public const string CambioComponentes = "CAMBIO_COMPONENTES";
}

/// <summary>Cómo se firmó (custody_vouchers.sign_method).</summary>
public static class CustodyVoucherSignMethods
{
    public const string Digital = "DIGITAL";
    public const string Fisico = "FISICO";
}

/// <summary>Dónde se firmó digitalmente (custody_vouchers.sign_channel).</summary>
public static class CustodyVoucherSignChannels
{
    public const string Presencial = "PRESENCIAL";
    public const string CuentaPropia = "CUENTA_PROPIA";
}
