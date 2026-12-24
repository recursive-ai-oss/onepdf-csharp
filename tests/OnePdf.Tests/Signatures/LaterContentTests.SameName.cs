using System.Globalization;

namespace OnePdf.Tests.Signatures;

/// <summary>Fields with the same full name are one field (ISO 32000-2 12.7.4.2), so a value set on one is judged for all.</summary>
public partial class LaterContentTests
{
    private const string NamedList = "4 0 R 9 0 R 10 0 R";

    private static string Named(string name, string extra = "", string type = "Tx") =>
        $"<< /Type /Annot /Subtype /Widget /FT /{type} /T ({name}) /Rect [10 100 100 120] /P 3 0 R /F 4 {extra} >>";

    private static byte[] SignedPair(string first, string second, params (int Number, string Body)[] more) =>
        Signed(0, [(3, Page(NamedList)), (5, Form(NamedList)), (9, first), (10, second), .. more]);

    [Theory]
    [InlineData("", "Accepted")]
    [InlineData("/V ()", "Accepted")]
    [InlineData("/Ff 1", "Refused")]
    [InlineData("/Ff 1 /V (1)", "Refused")]
    [InlineData("/V (1)", "Unchecked")]
    public void AFillIsJudgedForEveryFieldOfTheName(string other, string expected)
    {
        byte[] file = SignedPair(Named("total"), Named("total", other));
        Expect(Enum.Parse<Verdict>(expected), Update(file, (9, Named("total", "/V (999)"))));
    }

    [Theory]
    [InlineData("Btn", "/Ff 65536", "Refused")] // a push button
    [InlineData("Btn", "", "Unchecked")]
    [InlineData("Sig", "", "Unchecked")]
    [InlineData("Ch", "", "Accepted")]
    public void TheTypeOfEveryFieldOfTheNameCounts(string type, string other, string expected)
    {
        byte[] file = SignedPair(Named("total"), Named("total", other, type));
        Expect(Enum.Parse<Verdict>(expected), Update(file, (9, Named("total", "/V (999)"))));
    }

    [Fact]
    public void OneFieldWithSeveralWidgetsMayBeFilled()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R 10 0 R")), (5, Form("4 0 R 8 0 R")), (8, Parent("9 0 R 10 0 R")),
            (9, Child(string.Empty)), (10, Child(string.Empty)));
        Expect(Verdict.Accepted, Update(file, (8, Parent("9 0 R 10 0 R", "/V (999)"))));
    }

    [Fact]
    public void BothFieldsOfANameMayBeFilled()
    {
        byte[] file = SignedPair(Named("total"), Named("total"));
        Expect(Verdict.Accepted, Update(file, (9, Named("total", "/V (999)")), (10, Named("total", "/V (999)"))));
    }

    [Fact]
    public void AFieldOfTheNameThatShowedSomethingIsNotEmpty()
    {
        byte[] file = SignedPair(Named("total"), Named("total", "/AP << /N 11 0 R >>"), (11, Appearance("0 g 0 0 5 5 re f")));
        Expect(Verdict.Unchecked, Update(file, (9, Named("total", "/V (999)"))));
    }

    [Theory]
    [InlineData("orders", "order")]
    [InlineData("order", "orders")]
    [InlineData("Total", "total")]
    public void OtherNamesAreOtherFields(string filled, string readOnly)
    {
        byte[] file = SignedPair(Named(filled), Named(readOnly, "/Ff 1 /V (1)"));
        Expect(Verdict.Accepted, Update(file, (9, Named(filled, "/V (999)"))));
    }

    [Theory]
    [InlineData("total.", "total")]
    [InlineData("total", "..total")]
    [InlineData("order..total", "order.total")]
    [InlineData("\\376\\377\\000t\\000o\\000t\\000a\\000l", "total")] // UTF-16
    public void NamesAreComparedByTheirParts(string filled, string readOnly)
    {
        byte[] file = SignedPair(Named(filled), Named(readOnly, "/Ff 1 /V (1)"));
        Expect(Verdict.Refused, Update(file, (9, Named(filled, "/V (999)"))));
    }

    // One /T with a period is the same name as a field below another, and a value on a name reaches what is below it.
    [Theory]
    [InlineData("order.total", "Refused")]
    [InlineData("order", "Refused")]
    [InlineData("total", "Accepted")]
    public void ANameBuiltFromParentsIsTheSameName(string filled, string expected)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R 10 0 R")), (5, Form("4 0 R 8 0 R 10 0 R")), (8, Parent("9 0 R")),
            (9, Child("/T (total) /Ff 1 /V (1)")), (10, Named(filled)));
        Expect(Enum.Parse<Verdict>(expected), Update(file, (10, Named(filled, "/V (999)"))));
    }

    // A value set on a field reaches what is below another field of the same name.
    [Fact]
    public void AValueReachesBelowEveryFieldOfTheName()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R 10 0 R")), (5, Form("4 0 R 8 0 R 10 0 R")), (8, Parent("9 0 R")),
            (9, Child("/T (total) /Ff 1")), (10, "<< /T (order) /FT /Tx >>"));
        Expect(Verdict.Refused, Update(file, (10, "<< /T (order) /FT /Tx /V (999) >>")));
    }

    [Theory]
    [InlineData("/Ff 1", "Refused")]
    [InlineData("/V (1)", "Unchecked")]
    public void ANewFieldThatTakesANameWithAValueIsJudged(string held, string expected)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")), (9, Named("total", held)));
        Expect(Enum.Parse<Verdict>(expected),
            Update(file, (3, Page("4 0 R 9 0 R 40 0 R")), (5, Form("4 0 R 9 0 R 40 0 R")), (40, Named("total", "/V (999)"))));
    }

    [Theory]
    [InlineData("Tx", "/V (5)", "")]
    [InlineData("Tx", "/V (5)", "/V (6)")]
    [InlineData("Tx", "", "/RV (999)")]
    [InlineData("Ch", "", "/I [0]")]
    public void EveryChangeOfAValueIsJudgedForTheName(string type, string before, string after)
    {
        byte[] file = SignedPair(Named("total", before, type), Named("total", "/Ff 1", type));
        Expect(Verdict.Refused, Update(file, (9, Named("total", after, type))));
    }

    [Fact]
    public void AWidgetThatOnlyAPageListsCounts()
    {
        byte[] file = Signed(0, (3, Page(NamedList)), (5, Form("4 0 R 9 0 R")), (9, Named("total")), (10, Named("total", "/Ff 1")));
        Expect(Verdict.Refused, Update(file, (9, Named("total", "/V (999)"))));
    }

    // A widget whose /Parent is one field and that another one lists has both names.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWidgetListedUnderAnotherFieldHasBothNames(bool widgetIsFilled)
    {
        string Widget(string extra) => $"<< /Type /Annot /Subtype /Widget /Parent 8 0 R /Rect [10 100 100 120] /P 3 0 R /F 4 {extra} >>";
        string twin = "<< /FT /Tx /T (other) >>";
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R 11 0 R 12 0 R")), (8, "<< /T (order) /FT /Tx /Kids [9 0 R] >>"),
            (9, Widget(widgetIsFilled ? string.Empty : "/Ff 1")), (11, "<< /T (other) /FT /Tx /Kids [9 0 R] >>"),
            (12, widgetIsFilled ? "<< /FT /Tx /T (other) /Ff 1 >>" : twin));
        Expect(Verdict.Refused, widgetIsFilled
            ? Update(file, (9, Widget("/V (999)")))
            : Update(file, (12, "<< /FT /Tx /T (other) /V (999) >>")));
    }

    // Without a /Parent the field's own name counts as well as the one the list gives it.
    [Theory]
    [InlineData("total")]
    [InlineData("order.total")]
    public void AListedFieldWithoutAParentKeepsItsOwnName(string filled)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R 10 0 R")), (5, Form("4 0 R 8 0 R 10 0 R")), (8, "<< /T (order) /Kids [9 0 R] >>"),
            (9, Named("total", "/Ff 1 /V (1)")), (10, Named(filled)));
        Expect(Verdict.Refused, Update(file, (10, Named(filled, "/V (999)"))));
    }

    [Theory]
    [InlineData("total", "/Include /Fields [(total.)]", "Refused")]
    [InlineData("total.", "/Include /Fields [(total)]", "Refused")]
    [InlineData("order.total", "/Include /Fields [(order..total)]", "Refused")]
    [InlineData("order.total", "/Include /Fields [(.order)]", "Refused")]
    [InlineData("orders", "/Include /Fields [(order)]", "Accepted")]
    [InlineData("total", "/Exclude /Fields [(total.)]", "Accepted")]
    [InlineData("total.", "/Exclude /Fields [(total)]", "Accepted")]
    [InlineData("total", "/Exclude /Fields [(Total)]", "Refused")]
    [InlineData("total", "/All", "Refused")]
    [InlineData("total", "/Include /Fields [/x]", "Refused")] // what cannot be read may name any field
    [InlineData("total", "/Include /Fields (x)", "Refused")]
    [InlineData("total", "/Exclude /Fields [(total) 5]", "Refused")] // and exempts none
    public void LockNamesAreComparedByTheirParts(string name, string action, string expected)
    {
        byte[] file = SignedPair(Named(name), Named("x"), (4, Locking(action)));
        Expect(Enum.Parse<Verdict>(expected), Update(file, (9, Named(name, "/V (999)"))));
    }

    [Theory]
    [InlineData("/Include /Fields [(total)]")]
    [InlineData("/All")]
    public void ALockCoversTheNameThatAListGives(string action)
    {
        string widget = "<< /Type /Annot /Subtype /Widget /FT /Tx /Rect [10 100 100 120] /P 3 0 R /F 4 >>";
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (4, Locking(action)), (5, Form("4 0 R 8 0 R")),
            (8, "<< /T (total) /Kids [9 0 R] >>"), (9, widget));
        Expect(Verdict.Refused, Update(file, (9, widget[..^2] + "/V (999) >>")));
    }

    // A name too long or too deep to compare is taken to be any name.
    [Theory]
    [InlineData(40, "/Ff 1", "Refused")]
    [InlineData(40, "/V (1)", "Unchecked")]
    [InlineData(3, "/Ff 1", "Accepted")]
    public void ADeeplyNestedFieldMatchesEveryName(int depth, string extra, string expected)
    {
        var chain = new List<(int Number, string Body)> { (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R 40 0 R")), (9, Named("total")) };
        for (int i = 0; i < depth; i++)
        {
            string below = i + 1 < depth ? $"/Kids [{41 + i} 0 R]" : "/FT /Tx " + extra;
            string above = i > 0 ? $"/Parent {39 + i} 0 R" : string.Empty;
            chain.Add((40 + i, string.Create(CultureInfo.InvariantCulture, $"<< /T (p{i}) {above} {below} >>")));
        }

        byte[] file = Signed(0, [.. chain]);
        Expect(Enum.Parse<Verdict>(expected), Update(file, (9, Named("total", "/V (999)"))));
    }

    [Fact]
    public void ALockListTooLongToReadCountsForEveryField()
    {
        string names = string.Concat(Enumerable.Repeat("(x)", 100_001));
        byte[] file = SignedPair(Named("total"), Named("y"), (4, Locking($"/Include /Fields [{names}]")));
        Expect(Verdict.Refused, Update(file, (9, Named("total", "/V (999)"))));
    }

    private static string Locking(string action) =>
        $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig1) /Rect [0 0 0 0] /P 3 0 R /F 132 /V 6 0 R /Lock << /Action {action} >> >>";
}
