namespace OnePdf.Tests.Signatures;

/// <summary>A value set on a field is judged for every field that takes it from there (ISO 32000-2 12.7.4.1).</summary>
public partial class LaterContentTests
{
    private static string Parent(string kids, string extra = "", string type = "Tx") => $"<< /T (order) /FT /{type} /Kids [{kids}] {extra} >>";

    private static string Child(string extra = "/T (total)", int parent = 8) =>
        $"<< /Type /Annot /Subtype /Widget /Parent {parent} 0 R /Rect [10 100 100 120] /P 3 0 R /F 4 {extra} >>";

    private static byte[] SignedWithChild(string child, string type = "Tx", string parent = "", params (int Number, string Body)[] more) =>
        Signed(0, [(3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R")), (8, Parent("9 0 R", parent, type)), (9, child), .. more]);

    [Theory]
    [InlineData("/T (total)", "Accepted")]
    [InlineData("", "Accepted")] // a widget of the field itself
    [InlineData("/T (total) /Ff 1 /V (1)", "Accepted")] // takes nothing
    [InlineData("/T (total) /Ff 1", "Refused")]
    [InlineData("/Ff 1", "Refused")]
    [InlineData("/T (total) /FT /Btn /Ff 65536", "Refused")] // a push button
    [InlineData("/T (total) /FT /Btn", "Unchecked")]
    [InlineData("/T (total) /FT /Sig", "Unchecked")]
    public void AFilledValueIsJudgedForTheFieldThatTakesIt(string child, string expected) =>
        Expect(Enum.Parse<Verdict>(expected), Update(SignedWithChild(Child(child)), (8, Parent("9 0 R", "/V (999)"))));

    [Theory]
    [InlineData("/Include /Fields [(order.total)]", "Refused")]
    [InlineData("/Include /Fields [(other)]", "Accepted")]
    public void ALockedFieldTakesNoValue(string action, string expected)
    {
        string signature = $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig1) /Rect [0 0 0 0] /P 3 0 R /F 132 /V 6 0 R /Lock << /Action {action} >> >>";
        byte[] file = SignedWithChild(Child(), more: (4, signature));
        Expect(Enum.Parse<Verdict>(expected), Update(file, (8, Parent("9 0 R", "/V (999)"))));
    }

    [Fact]
    public void AValueReachesAnyDepth()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R")), (8, Parent("10 0 R")),
            (10, "<< /T (part) /Parent 8 0 R /Kids [9 0 R] >>"), (9, Child("/T (total) /Ff 1", parent: 10)));
        Expect(Verdict.Refused, Update(file, (8, Parent("10 0 R", "/V (999)"))));
    }

    // A field takes its value through /Parent, whether or not the parent lists it.
    [Fact]
    public void AFieldThatItsParentDoesNotListCounts()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R")), (8, Parent(string.Empty)), (9, Child("/T (total) /Ff 1")));
        Expect(Verdict.Refused, Update(file, (8, Parent(string.Empty, "/V (999)"))));
    }

    [Fact]
    public void TheSameInTwoSteps()
    {
        byte[] file = SignedWithChild(Child("/T (total) /Ff 1"));
        file = Update(file, (8, Parent("9 0 R", "/V (1)")));
        Expect(Verdict.Refused, Update(file, (8, Parent("9 0 R", "/V (999)"))));
    }

    [Theory]
    [InlineData("Ch", "Accepted")]
    [InlineData("Tx", "Unchecked")]
    public void OnlyAChoiceFieldIsEmptyWithAnEmptyArray(string type, string expected) =>
        Expect(Enum.Parse<Verdict>(expected), Update(SignedWithChild(Child(), type, "/V []"), (8, Parent("9 0 R", "/V (999)", type))));

    [Theory]
    [InlineData("kid")]
    [InlineData("parent")]
    public void AFieldThatIsAStreamIsNotTakenForNone(string what)
    {
        byte[] file = what == "kid"
            ? SignedWithChild(Stream(string.Empty, " /Subtype /Widget /Parent 8 0 R /T (total) /Ff 1 /Rect [10 100 100 120]"))
            : SignedWithChild(Child("/T (total)", parent: 10), more: (10, Stream(string.Empty, " /Parent 8 0 R /Ff 1")));
        Expect(Verdict.Refused, Update(file, (8, Parent("9 0 R", "/V (999)"))));
    }

    // No viewer reads a number, a name or an array as a field or an annotation.
    [Theory]
    [InlineData("5")]
    [InlineData("/Name")]
    [InlineData("[1]")]
    public void AStrayEntryInTheListsDoesNotStopAFill(string stray)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R " + stray)), (5, Form("4 0 R 8 0 R " + stray)), (8, Parent("9 0 R")), (9, Child()));
        Expect(Verdict.Accepted, Update(file, (8, Parent("9 0 R", "/V (999)"))));
    }

    // Annotations that have nothing to do with the form do not use up what the walk may visit.
    [Fact]
    public void ManyOtherAnnotationsDoNotStopAFill()
    {
        string links = string.Concat(Enumerable.Repeat(" 20 0 R", 66_000));
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R" + links)), (5, Form("4 0 R 8 0 R")), (8, Parent("9 0 R")), (9, Child()),
            (20, "<< /Type /Annot /Subtype /Link /Rect [0 0 1 1] /Border [0 0 0] >>"));
        Expect(Verdict.Accepted, Update(file, (8, Parent("9 0 R", "/V (999)"))));
    }
}
