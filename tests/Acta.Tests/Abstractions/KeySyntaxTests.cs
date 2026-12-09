using Xunit;

namespace Acta.Tests.Abstractions;

/// <summary>
/// A key is any text, trimmed and kept exact, without a control character or an unpaired surrogate; display values are stored as given.
/// </summary>
public class KeySyntaxTests
{
    [Theory]
    [InlineData("Invoice-7", "Invoice-7")]
    [InlineData(" ORDER#42 ", "ORDER#42")]
    [InlineData("auth0|123", "auth0|123")]
    [InlineData("sys.retention", "sys.retention")]
    [InlineData("!~", "!~")]
    [InlineData(" Ana Novak ", "Ana Novak")]
    [InlineData("naro\u010dilo 42", "naro\u010dilo 42")]
    [InlineData("\u6ce8\u6587-42", "\u6ce8\u6587-42")]
    [InlineData("order \ud83d\ude00", "order \ud83d\ude00")]
    [InlineData("\u00a0padded\u00a0", "padded")]
    public void Canonicalize_trims_and_keeps_the_text_exact(string value, string expected) =>
        Assert.Equal(expected, KeySyntax.Canonicalize(value, "key"));

    [Fact]
    public void Two_spellings_of_one_accented_letter_are_two_keys() =>
        Assert.NotEqual(KeySyntax.Canonicalize("caf\u00e9", "key"), KeySyntax.Canonicalize("cafe\u0301", "key"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u00a0")]
    [InlineData("nul\0inside")]
    [InlineData("tab\tinside")]
    [InlineData("line\nbreak")]
    [InlineData("return\rinside")]
    [InlineData("escape\u001binside")]
    [InlineData("delete\u007finside")]
    [InlineData("next\u0085line")]
    public void Canonicalize_rejects_an_empty_key_and_a_control_character(string value) =>
        Assert.Throws<ArgumentException>(() => KeySyntax.Canonicalize(value, "key"));

    // Not theory rows: an attribute's text is stored as UTF-8, which cannot hold half a pair.
    [Fact]
    public void Canonicalize_rejects_a_surrogate_without_its_pair()
    {
        foreach (var value in (string[])["high-alone-\ud83d", "\ude00-low-alone", "swapped-\ude00\ud83d-pair", "high-\ud83d-then-text"])
        {
            Assert.Throws<ArgumentException>(() => KeySyntax.Canonicalize(value, "key"));
        }
    }

    [Fact]
    public void Canonicalize_caps_the_trimmed_length_in_utf16_code_units()
    {
        Assert.Equal(128, KeySyntax.Canonicalize($" {new string('K', 128)} ", "key").Length);
        Assert.Throws<ArgumentException>(() => KeySyntax.Canonicalize(new string('K', 129), "key"));
        Assert.Throws<ArgumentException>(() => KeySyntax.Canonicalize(new string('K', 65), "key", NameSyntax.DefaultMaxLength));

        // A character outside the basic plane is two code units, so 64 of them fill a key.
        var sixtyFour = string.Concat(Enumerable.Repeat("\ud83d\ude00", 64));
        Assert.Equal(128, KeySyntax.Canonicalize(sixtyFour, "key").Length);
        Assert.Equal(128, KeySyntax.Canonicalize(new string('\u6ce8', 128), "key").Length);
        Assert.Throws<ArgumentException>(() => KeySyntax.Canonicalize(sixtyFour + "x", "key"));
    }

    [Fact]
    public void Display_values_preserve_case_and_unicode() => TextLimits.ValidateDisplayValue("EU-West résumé", "value");
}
