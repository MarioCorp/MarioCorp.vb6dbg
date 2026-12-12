using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public sealed class ObjectLayoutResolverTests
{
    [Fact]
    public void Resolve_WithoutProvider_ReturnsUnavailableWhenPdbHasNoMembers()
    {
        var members = ObjectLayoutResolver.Resolve("Customer", Array.Empty<DataMemberSymbol>(), null);

        Assert.Empty(members);
    }

    [Fact]
    public void Resolve_UsesExplicitProviderOnlyWhenPdbHasNoMembers()
    {
        var referenceLayout = new TestObjectLayoutProvider(new Dictionary<string, IReadOnlyList<DataMemberSymbol>>
        {
            ["Customer"] = new[]
            {
                new DataMemberSymbol { Name = "m_lId", DataType = Vb6DataType.Long, Offset = 0x38 },
                new DataMemberSymbol { Name = "m_sFirstName", DataType = Vb6DataType.String, Offset = 0x6C },
            },
        });

        var members = ObjectLayoutResolver.Resolve("Customer", Array.Empty<DataMemberSymbol>(), referenceLayout);

        Assert.Collection(members,
            member => Assert.Equal(("m_lId", 0x38), (member.Name, member.Offset)),
            member => Assert.Equal(("m_sFirstName", 0x6C), (member.Name, member.Offset)));
        Assert.Equal(new[] { "Customer" }, referenceLayout.RequestedTypes);
    }

    [Fact]
    public void Resolve_PrefersPdbMembersAndDoesNotConsultExplicitProvider()
    {
        var pdbMembers = new[]
        {
            new DataMemberSymbol { Name = "VerifiedMember", DataType = Vb6DataType.Integer, Offset = 0x10 },
        };
        var referenceLayout = new TestObjectLayoutProvider(new Dictionary<string, IReadOnlyList<DataMemberSymbol>>());

        var members = ObjectLayoutResolver.Resolve("SomeClass", pdbMembers, referenceLayout);

        Assert.Same(pdbMembers, members);
        Assert.Empty(referenceLayout.RequestedTypes);
    }

    [Fact]
    public void Resolve_ReturnsUnavailableWhenExplicitProviderDoesNotOwnType()
    {
        var referenceLayout = new TestObjectLayoutProvider(new Dictionary<string, IReadOnlyList<DataMemberSymbol>>
        {
            ["Customer"] = new[]
            {
                new DataMemberSymbol { Name = "m_lId", DataType = Vb6DataType.Long, Offset = 0x38 },
            },
        });

        var members = ObjectLayoutResolver.Resolve("UnknownClass", Array.Empty<DataMemberSymbol>(), referenceLayout);

        Assert.Empty(members);
        Assert.Equal(new[] { "UnknownClass" }, referenceLayout.RequestedTypes);
    }

    private sealed class TestObjectLayoutProvider(
        IReadOnlyDictionary<string, IReadOnlyList<DataMemberSymbol>> layouts) : IObjectLayoutProvider
    {
        public List<string> RequestedTypes { get; } = new();

        public IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName)
        {
            RequestedTypes.Add(typeName);
            return layouts.TryGetValue(typeName, out var members)
                ? members
                : Array.Empty<DataMemberSymbol>();
        }
    }
}
