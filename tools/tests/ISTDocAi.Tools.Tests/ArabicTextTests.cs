using ISTDocAi.ReportPdf;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
public sealed class ArabicTextTests
{
    // The expected text is written in the order the eye reads it on a left-to-right line.
    private const string Shipping = "\ufee6\ufea4\ufeb7";
    private static string Bill => "\ufe94\ufebc\ufef4\ufedf\ufeee\ufe91"; // the word for a bill of lading, joined and reversed

    [TestCase("CARGO MANIFEST (2) 26-09.pdf")][TestCase("")][TestCase("caf\u00e9 100%.pdf")]
    public void Latin_text_is_unchanged(string text) => Assert.That(ArabicText.Display(text), Is.EqualTo(text));
    [Test]
    public void Letters_join_and_the_word_is_reversed_while_the_extension_stays_at_the_end() =>
        Assert.That(ArabicText.Display("\u0628\u0648\u0644\u064a\u0635\u0629.pdf"), Is.EqualTo(Bill + ".pdf"));
    [Test]
    public void Numbers_keep_their_order_and_brackets_stay_around_them()
    {
        const string bill = "\u0628\u0648\u0644\u064a\u0635\u0629", shipping = "\u0634\u062d\u0646";
        Assert.That(ArabicText.Display(bill + " " + shipping + " 12.5.pdf"), Is.EqualTo("12.5 " + Shipping + " " + Bill + ".pdf"));
        Assert.That(ArabicText.Display(bill + " (1).pdf"), Is.EqualTo("(1) " + Bill + ".pdf"));
        Assert.That(ArabicText.Display(bill + " (" + shipping + ").pdf"), Is.EqualTo("(" + Shipping + ") " + Bill + ".pdf"));
        Assert.That(ArabicText.Display(bill + " (COPY).pdf"), Is.EqualTo(Bill + " (COPY).pdf"));
        Assert.That(ArabicText.Display("MSC 77 " + bill + " 12 ok"), Is.EqualTo("MSC 77 12 " + Bill + " ok"));
    }
    [Test]
    public void Lam_alef_is_one_shape_after_joining_and_not_joining_letters()
    {
        Assert.That(ArabicText.Display("\u0644\u0627"), Is.EqualTo("\ufefb"));
        Assert.That(ArabicText.Display("\u0628\u0644\u0627"), Is.EqualTo("\ufefc\ufe91"));
        Assert.That(ArabicText.Display("\u0627\u0644\u0623"), Is.EqualTo("\ufef7\ufe8d"));
    }
    [Test]
    public void Text_that_a_PDF_cannot_show_is_removed_or_marked()
    {
        Assert.That(ArabicText.Printable(" \u200fa\tb\u202e\ud83d\ude00\u4e2d.pdf "), Is.EqualTo("a b???.pdf"));
        Assert.That(ArabicText.Printable("e\u0301 \u0628\u064e\u0627"), Is.EqualTo("\u00e9 \u0628\u0627"));
        Assert.That(ArabicText.Printable("\ud83d"), Is.EqualTo("?"));
    }
}
