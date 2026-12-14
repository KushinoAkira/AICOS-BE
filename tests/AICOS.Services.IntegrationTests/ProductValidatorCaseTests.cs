using System.Reflection;
using AICOS.BuildingBlocks.Validation;
using AICOS.MenuCatalog.Api.Domain;
using AICOS.MenuCatalog.Api.Features.Products;
using ValidationFailedException = AICOS.BuildingBlocks.Exceptions.ValidationFailedException;

namespace AICOS.Services.IntegrationTests;

// Approved Test Case IDs BE-MENU-001..012 (AT-BE-01..04 ProductValidator). Oracle: SOURCE CONTRACT.
// ProductValidator is internal (ValidateGroup/ValidateDependencies private), so it is invoked by reflection:
// no production seam is added. BE-MENU-007/008 are read as configuration checks, which is what the source validates.
[Trait("TestLevel", "Unit")]
public sealed class ProductValidatorCaseTests
{
    private static readonly Type Validator = typeof(ProductResponse).Assembly
        .GetType("AICOS.MenuCatalog.Api.Features.Products.ProductValidator", throwOnError: true)!;

    private static object? Call(string method, params object?[] args) =>
        Validator.GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null);

    private static ProductOptionRequest Option(string name, decimal delta = 0, bool isDefault = false, string? group = null, string? option = null) =>
        new(name, delta, isDefault, group, option);

    private static OptionGroupRequest Group(string name, SelectionType type, int? max = null, params ProductOptionRequest[] options) =>
        new(name, OptionKind.Other, type, false, max, null, [.. options]);

    private static ProductRequest Product(string? name = "Latte", decimal? price = 55_000, List<OptionGroupRequest>? groups = null, List<string>? tags = null) =>
        new(Guid.NewGuid(), name, null, null, price, tags, groups);

    private static IDictionary<string, string[]> Errors(ProductRequest request) =>
        Assert.Throws<ValidationFailedException>(() => Call("EnsureValid", request)).Errors.ToDictionary(e => e.Key, e => e.Value);

    private static ValidationErrors GroupErrors(OptionGroupRequest group)
    {
        var errors = new ValidationErrors();
        Call("ValidateGroup", errors, "g", group);
        return errors;
    }

    private static ValidationErrors DependencyErrors(params OptionGroupRequest[] groups)
    {
        var errors = new ValidationErrors();
        Call("ValidateDependencies", errors, groups.ToList());
        return errors;
    }

    [Fact(DisplayName = "BE-MENU-001 [N] EnsureValid accepts a valid product")]
    public void Menu001() => FluentActions.Invoking(() => Call("EnsureValid",
        Product(groups: [Group("Size", SelectionType.Single, null, Option("M", isDefault: true), Option("L", 5_000))]))).Should().NotThrow();

    [Theory(DisplayName = "BE-MENU-002 [A] blank name, non-positive price and an empty option group are reported")]
    [InlineData(0)]
    [InlineData(-1)]
    public void Menu002(int price) =>
        Errors(Product(name: " ", price: price, groups: [Group("Topping", SelectionType.Multiple)]))
            .Keys.Should().Contain(["Name", "BasePrice", "OptionGroups[0].Options"]);

    [Fact(DisplayName = "BE-MENU-003 [B] the source limits are inclusive: price, tags and group count")]
    public void Menu003()
    {
        var tags = Enumerable.Range(0, 10).Select(i => new string('t', 29) + i).ToList();
        var groups = Enumerable.Range(0, 10).Select(i => Group($"G{i}", SelectionType.Multiple, null, Option("a"))).ToList();
        FluentActions.Invoking(() => Call("EnsureValid", Product(price: 100_000_000m, groups: groups, tags: tags))).Should().NotThrow();

        groups.Add(Group("G10", SelectionType.Multiple, null, Option("a")));
        tags.Add("extra");
        Errors(Product(price: 100_000_001m, groups: groups, tags: tags)).Keys.Should().Contain(["BasePrice", "Tags", "OptionGroups"]);
    }

    [Fact(DisplayName = "BE-MENU-004 [N] ValidateGroup accepts valid single and multiple groups")]
    public void Menu004()
    {
        GroupErrors(Group("Size", SelectionType.Single, null, Option("M", isDefault: true), Option("L"))).HasAny.Should().BeFalse();
        GroupErrors(Group("Topping", SelectionType.Multiple, 2, Option("a"), Option("b"))).HasAny.Should().BeFalse();
    }

    [Fact(DisplayName = "BE-MENU-005 [A] ValidateGroup reports bad max selection, two defaults and a negative price")]
    public void Menu005()
    {
        GroupErrors(Group("T", SelectionType.Multiple, 3, Option("a"), Option("b"))).Has("g.MaxSelections").Should().BeTrue();
        GroupErrors(Group("S", SelectionType.Single, null, Option("a", isDefault: true), Option("b", isDefault: true))).Has("g.Options").Should().BeTrue();
        GroupErrors(Group("T", SelectionType.Multiple, null, Option("a", -1))).Has("g.Options[0].PriceDelta").Should().BeTrue();
    }

    [Theory(DisplayName = "BE-MENU-006 [B] ValidateGroup bounds MaxSelections to 1..number of options")]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void Menu006(int max, bool invalid) =>
        GroupErrors(Group("T", SelectionType.Multiple, max, Option("a"), Option("b"))).Has("g.MaxSelections").Should().Be(invalid);

    private static readonly OptionGroupRequest Base = Group("Temp", SelectionType.Single, null, Option("Iced"), Option("Hot"));

    [Fact(DisplayName = "BE-MENU-007 [N] a dependency on an existing option of another group is valid")]
    public void Menu007() =>
        DependencyErrors(Base, Group("Topping", SelectionType.Multiple, null, Option("Foam", group: "temp", option: " iced "))).HasAny.Should().BeFalse();

    [Fact(DisplayName = "BE-MENU-008 [A] a dependency on a missing or half-named parent is reported")]
    public void Menu008()
    {
        DependencyErrors(Base, Group("Topping", SelectionType.Multiple, null, Option("Foam", group: "Temp", option: "Warm")))
            .Has("OptionGroups[1].Options[0].Requires").Should().BeTrue();
        DependencyErrors(Base, Group("Topping", SelectionType.Multiple, null, Option("Foam", group: "Temp")))
            .Has("OptionGroups[1].Options[0].Requires").Should().BeTrue();
    }

    [Fact(DisplayName = "BE-MENU-009 [B] no groups is valid; own-group and chained dependencies are reported")]
    public void Menu009()
    {
        DependencyErrors().HasAny.Should().BeFalse();
        DependencyErrors(Group("A", SelectionType.Multiple, null, Option("x"), Option("y", group: "A", option: "x")))
            .Has("OptionGroups[0].Options[1].Requires").Should().BeTrue();
        DependencyErrors(
                Base,
                Group("B", SelectionType.Multiple, null, Option("b", group: "Temp", option: "Iced")),
                Group("C", SelectionType.Multiple, null, Option("c", group: "B", option: "b")))
            .Has("OptionGroups[2].Options[0].Requires").Should().BeTrue();
    }

    private static List<OptionGroup> Entities(List<OptionGroupRequest>? groups) => ((IEnumerable<OptionGroup>)Call("ToEntities", groups)!).ToList();

    [Fact(DisplayName = "BE-MENU-010 [N] ToEntities of null or an empty list is empty")]
    public void Menu010()
    {
        Entities(null).Should().BeEmpty();
        Entities([]).Should().BeEmpty();
    }

    [Fact(DisplayName = "BE-MENU-011 [N] ToEntities maps group and option values and links the dependency")]
    public void Menu011()
    {
        var built = Entities([Base, Group("Topping", SelectionType.Multiple, 1, Option("Foam", 5_000, true, "Temp", "Iced"))]);

        built.Select(g => g.Name).Should().Equal("Temp", "Topping");
        built.Select(g => g.SortOrder).Should().Equal(0, 1);
        built[1].SelectionType.Should().Be(SelectionType.Multiple);
        built[1].MaxSelections.Should().Be(1);
        var foam = built[1].Options.Single();
        (foam.Name, foam.PriceDelta, foam.IsDefault).Should().Be(("Foam", 5_000m, true));
        foam.RequiresOptionId.Should().Be(built[0].Options.First(o => o.Name == "Iced").Id);
    }

    [Fact(DisplayName = "BE-MENU-012 [A] ToEntities with an unknown dependency throws: validation is caller-owned")]
    public void Menu012() =>
        Assert.Throws<KeyNotFoundException>(() => Entities([Group("T", SelectionType.Multiple, null, Option("x", group: "No", option: "no"))]));
}
