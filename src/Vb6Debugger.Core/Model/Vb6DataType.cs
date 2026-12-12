namespace Vb6Debugger.Core.Model;

public enum Vb6DataType
{
    Empty,
    Null,
    Integer,
    Long,
    Single,
    Double,
    Currency,
    Date,
    String,      // BSTR
    Object,      // Object/class reference
    Variant,
    Boolean,
    Byte,
    Decimal,
    Udt,         // User-defined type
    Array,
    Error,
    Unknown
}

public static class Vb6DataTypeExtensions
{
    public static string ToVbTypeName(this Vb6DataType t) => t switch
    {
        Vb6DataType.Integer => "Integer",
        Vb6DataType.Long => "Long",
        Vb6DataType.Single => "Single",
        Vb6DataType.Double => "Double",
        Vb6DataType.Currency => "Currency",
        Vb6DataType.Date => "Date",
        Vb6DataType.String => "String",
        Vb6DataType.Object => "Object",
        Vb6DataType.Variant => "Variant",
        Vb6DataType.Boolean => "Boolean",
        Vb6DataType.Byte => "Byte",
        Vb6DataType.Decimal => "Decimal",
        Vb6DataType.Udt => "UDT",
        Vb6DataType.Array => "Array",
        _ => t.ToString()
    };
}
