using Vb6Debugger.Core.Model;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>How a decoded value with no raw data is shown. A null BSTR is an empty string in VB6.</summary>
public sealed class Vb6ValueDisplayTests
{
    [Fact]
    public void NullString_IsShownAsAnEmptyString_NotNothing()
    {
        var value = Vb6Value.Create(Vb6DataType.String, null);

        Assert.Equal("\"\"", value.DisplayValue);
        Assert.Equal("String", value.TypeName);
    }

    [Fact]
    public void EmptyString_AndNullString_AreShownTheSame()
    {
        Assert.Equal(
            Vb6Value.Create(Vb6DataType.String, string.Empty).DisplayValue,
            Vb6Value.Create(Vb6DataType.String, null).DisplayValue);
    }

    [Fact]
    public void NonEmptyString_KeepsItsQuotes()
    {
        Assert.Equal("\"abc\"", Vb6Value.Create(Vb6DataType.String, "abc").DisplayValue);
    }

    [Theory]
    [InlineData(Vb6DataType.Object, "Nothing")]
    [InlineData(Vb6DataType.Variant, "Empty")]
    [InlineData(Vb6DataType.Empty, "Empty")]
    [InlineData(Vb6DataType.Null, "Null")]
    public void OtherTypesWithNoRawData_KeepTheirExistingDisplay(Vb6DataType type, string expected)
    {
        Assert.Equal(expected, Vb6Value.Create(type, null).DisplayValue);
    }

    /// <summary>
    /// A debugger must show the same text on every machine: dates in ISO order (03/04/2026 reads as March 4 or April 3), Currency
    /// as a plain number, whatever the Windows regional settings or the thread culture are.
    /// </summary>
    [Theory]
    [InlineData("de-DE")]
    [InlineData("el-GR")]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void DateCurrencyAndNumbers_AreCultureIndependent(string culture)
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
            Assert.Equal("2026-03-04 05:06:07", Vb6Value.Create(Vb6DataType.Date, new DateTime(2026, 3, 4, 5, 6, 7)).DisplayValue);
            Assert.Equal("12345.6789", Vb6Value.Create(Vb6DataType.Currency, 12345.6789m).DisplayValue);
            Assert.Equal("100", Vb6Value.Create(Vb6DataType.Currency, 100m).DisplayValue);
            Assert.Equal("1234567.125", Vb6Value.Create(Vb6DataType.Double, 1234567.125).DisplayValue);
            Assert.Equal("3.25", Vb6Value.Create(Vb6DataType.Single, 3.25f).DisplayValue);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData(unchecked((int)0x800A07FA), "Error 2042")]    // CVErr(2042), the probe's m_vErr
    [InlineData(unchecked((int)0x800A0005), "Error 5")]
    [InlineData(unchecked((int)0x80020004), "Error 448")]     // an omitted optional argument
    [InlineData(unchecked((int)0x80004005), "Error 0x80004005")]
    public void ErrorVariant_ShowsTheVb6ErrorNumber(int scode, string expected) =>
        Assert.Equal(expected, Vb6Value.Create(Vb6DataType.Error, scode).DisplayValue);
}
