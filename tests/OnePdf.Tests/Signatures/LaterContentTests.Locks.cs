namespace OnePdf.Tests.Signatures;

/// <summary>Which fields a signature's lock covers (ISO 32000-2 12.7.5.5).</summary>
public partial class LaterContentTests
{
    // A filled field named order.total (or orders.total) after a signature that locks by name.
    private static byte[] FilledUnderLock(string action, string root, bool throughParent)
    {
        string signature = $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig1) /Rect [0 0 0 0] /P 3 0 R /F 132 /V 6 0 R /Lock << /Action {action} >> >>";
        string Group(string value) => $"<< /T ({root}) /FT /Tx /Kids [9 0 R] {value} >>";
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (4, signature), (5, Form("4 0 R 8 0 R")), (8, Group(string.Empty)), (9, Child()));
        return throughParent ? Update(file, (8, Group("/V (999)"))) : Update(file, (9, Child("/T (total) /V (999)")));
    }

    [Theory]
    [InlineData("/Include /Fields [(order)]", "order", "Refused")]
    [InlineData("/Include /Fields [(order.total)]", "order", "Refused")]
    [InlineData("/Include /Fields [(order)]", "orders", "Accepted")]
    [InlineData("/Include /Fields [(order.tot)]", "order", "Accepted")]
    [InlineData("/Include /Fields [(total)]", "order", "Accepted")]
    [InlineData("/All", "order", "Refused")]
    [InlineData("/Exclude /Fields [(order.total) (order)]", "order", "Accepted")]
    public void ALockedNameCoversTheFieldsBelowIt(string action, string root, string expected)
    {
        foreach (bool throughParent in new[] { false, true })
        {
            Expect(Enum.Parse<Verdict>(expected), FilledUnderLock(action, root, throughParent));
        }
    }

    // Excluding a name leaves only that very field open.
    [Fact]
    public void AnExcludedNameDoesNotReachBelow() =>
        Expect(Verdict.Refused, FilledUnderLock("/Exclude /Fields [(order)]", "order", throughParent: false));
}
