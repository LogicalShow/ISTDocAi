using ISTDocAi.Application.Services.DocAi.Iso6346Service;
using ISTDocAi.Domain.Dtos.DocAi;
using NUnit.Framework;

namespace ISTDocAi.Application.Tests.DocAi.Services;

public sealed class SealNumberNormalizerTests
{
    [TestCase("/SEAL#3006275,", "3006275")]
    [TestCase("SEAL NO: ABC123", "ABC123")]
    [TestCase("Seal# 12-34", "12-34")]
    [TestCase("SEAL:5544", "5544")]
    [TestCase("  /sEaL nO. #:\t.abc123; ", "abc123")]
    [TestCase("SEAL NUMBER: 0001", "0001")]
    [TestCase("SEAL NOEL123", "NOEL123")]
    [TestCase("SEAL: SEAL#123", "SEAL#123")]
    [TestCase("\u00a0ML-EG 1234\u2003;\t. ,\r\n", "ML-EG 1234")]
    public void Cleans_value_and_retains_original_text_and_metadata(string value, string expected)
    {
        var seal = new ExtractedField(value, null, .87, 3);

        Assert.That(SealNumberNormalizer.Normalize(seal), Is.EqualTo(new ExtractedField(expected, value, .87, 3)));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t\r\n")]
    [TestCase("QS7907820")]
    [TestCase("2755840")]
    [TestCase("FCL/FCL")]
    [TestCase("3018841")]
    [TestCase("ML-EG 1234")]
    [TestCase("SEALED 123")]
    [TestCase("SEALNUMBERED 123")]
    [TestCase("SEAL001")] // no separator after SEAL: may be the printed seal itself
    [TestCase("SEAL5566")]
    [TestCase("SEALNO123")]
    [TestCase("SEALNUMBER123")]
    [TestCase("SEAL")]
    [TestCase("/SEAL#")]
    [TestCase("/SEAL#---")]
    [TestCase("SEAL NO")]
    [TestCase("SEAL NO.,")]
    [TestCase("SEAL;")]
    [TestCase(",")]
    public void Returns_same_field_when_cleaning_is_unnecessary_or_produces_no_value(string? value)
    {
        var seal = new ExtractedField(value, null, .87, 3);

        Assert.That(SealNumberNormalizer.Normalize(seal), Is.SameAs(seal));
    }

    [Test]
    public void Returns_null_for_missing_field()
    {
        Assert.That(SealNumberNormalizer.Normalize(null), Is.Null);
    }

    [Test]
    public void Preserves_existing_raw_text()
    {
        var seal = new ExtractedField("/SEAL#3006275,", "printed seal", .87, 3);

        Assert.That(SealNumberNormalizer.Normalize(seal), Is.EqualTo(seal with { Value = "3006275" }));
    }
}
