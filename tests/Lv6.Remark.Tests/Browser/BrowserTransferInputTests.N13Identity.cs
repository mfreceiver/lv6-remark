using Avalonia.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    private static readonly Lazy<N13Hit[]> N13FixtureHits = new(() =>
        ScanN13Assembly(typeof(N13Fixture).Assembly.Location)
            .Where(hit => N13TypeOrNested(hit.Diagnostic.Type, typeof(N13Fixture).FullName!))
            .ToArray());

    public static TheoryData<string, string, string, string> N13CompiledReferenceCases => new()
    {
        { "", "Assign(Avalonia.Controls.ItemsControl) -> Void", N13Setter, "callvirt" },
        { "", "Coalesce(Avalonia.Controls.ItemsControl) -> System.Collections.IEnumerable", N13Setter, "callvirt" },
        { "", "SetValue(Avalonia.Controls.ItemsControl) -> Void", N13ItemsProperty, "ldsfld" },
        { "", "ClearValue(Avalonia.Controls.ItemsControl) -> Void", N13ItemsProperty, "ldsfld" },
        { "", "Generic``1(Avalonia.Controls.ItemsControl) -> Void", N13Setter, "callvirt" },
        { "", "Ref(Avalonia.Controls.ItemsControl,ref Int32&) -> Void", N13Setter, "callvirt" },
        { "", "In(Avalonia.Controls.ItemsControl,in Int32&) -> Void", N13Setter, "callvirt" },
        { "", "Out(Avalonia.Controls.ItemsControl,out Int32&) -> Void", N13Setter, "callvirt" },
        { "+Nested", "Write(Avalonia.Controls.ItemsControl) -> Void", N13Setter, "callvirt" },
        { "+Implementation", typeof(N13Fixture.IWrite).FullName!.Replace('+', '.') + ".Write(Avalonia.Controls.ItemsControl) -> Void", N13Setter, "callvirt" },
        { "", "Async(Avalonia.Controls.ItemsControl) -> System.Threading.Tasks.Task", N13Setter, "callvirt" },
        { "", "Iterator(Avalonia.Controls.ItemsControl) -> System.Collections.Generic.IEnumerable`1<Int32>", N13Setter, "callvirt" },
        { "", "InterfaceGroup(" + N13SessionInterface + ") -> System.Func`3<String,System.Threading.CancellationToken,System.Threading.Tasks.Task>",
            N13SessionInterface + "::RefreshFolderAsync(String,System.Threading.CancellationToken) -> System.Threading.Tasks.Task", "ldvirtftn" },
        { "", "ConcreteGroup(" + N13Session + ") -> System.Func`4<String," + N13Services + "BrowserSortOrder,System.Threading.CancellationToken,System.Threading.Tasks.Task>",
            N13Session + "::" + N13Refresh, "ldftn" },
        { "", "SelectedThroughAlias(Object) -> String", N13Window + "::get_SelectedPath", "callvirt" },
        { "", "SelectionThroughAlias(Object) -> " + N13Services + "BrowserSelection", N13Selection, "callvirt" },
    };

    [Theory]
    [MemberData(nameof(N13CompiledReferenceCases))]
    public void N13CompiledReferencesKeepMetadataIdentity(string nestedType, string member, string symbol, string instruction)
    {
        N13Hit hit = Assert.Single(N13FixtureHits.Value, candidate =>
            candidate.Diagnostic.Type == typeof(N13Fixture).FullName + nestedType && candidate.Diagnostic.Member == member);
        Assert.Equal(symbol, hit.Diagnostic.Target);
        Assert.EndsWith(":" + instruction, hit.Location, StringComparison.Ordinal);
    }

    public static TheoryData<string, string, bool> N13GeneratedReferenceCases => new()
    {
        { "Captured", N13Selection, false },
        { "Anonymous", N13Selection, false },
        { "Local", N13Selection, false },
        { "AnonymousAsync", N13Setter, true },
    };

    [Theory]
    [MemberData(nameof(N13GeneratedReferenceCases))]
    public void N13GeneratedReferencesKeepTheirOwnOwner(string outer, string symbol, bool stateMachine)
    {
        string generatedName = "<" + outer + ">";
        N13Hit hit = Assert.Single(N13FixtureHits.Value, candidate => stateMachine
            ? candidate.Diagnostic.Type.Contains(generatedName, StringComparison.Ordinal) && candidate.Diagnostic.Member == "MoveNext() -> Void"
            : candidate.Diagnostic.Member.StartsWith(generatedName, StringComparison.Ordinal));
        Assert.False(IsN13NamedMember(hit.Diagnostic.Type, hit.Diagnostic.Member));
        Assert.Equal(symbol, hit.Diagnostic.Target);
    }

    [Theory]
    [InlineData("AnonymousObject")]
    [InlineData("NamedTuple")]
    [InlineData("Deconstruction")]
    [InlineData("Pattern")]
    [InlineData("OutVariable")]
    [InlineData("PrimaryParameter")]
    [InlineData("EnumMember")]
    [InlineData("NameOf")]
    [InlineData("InterpolationFormat")]
    [InlineData("UnrelatedPath")]
    [InlineData("PublishedPath")]
    public void N13UnrelatedNamesProduceNoReference(string member)
    {
        Assert.DoesNotContain(N13FixtureHits.Value, hit => hit.Diagnostic.Member.StartsWith(member + "(", StringComparison.Ordinal));
    }

    [Fact]
    public void N13SerializedTypeNamesAllowDeepNamesAndStopAtTheNodeBudget()
    {
        string supported = "System.Int32" + string.Concat(Enumerable.Repeat("[]", 128));
        Assert.True(N13ParseMetadataTypeName(supported).IsArray);

        string excessive = "System.Int32" + string.Concat(Enumerable.Repeat("[]", N13MetadataTypeNameNodes * 2));
        Assert.Throws<InvalidOperationException>(() => N13ParseMetadataTypeName(excessive));
    }

    // Compiled by the test project. The scanner inspects these bodies without running them.
    private static class N13Fixture
    {
        public static void Assign(ItemsControl control) => control.ItemsSource = Array.Empty<object>();
        public static System.Collections.IEnumerable Coalesce(ItemsControl control) => control.ItemsSource ??= Array.Empty<object>();
        public static void SetValue(ItemsControl control) => control.SetValue(ItemsControl.ItemsSourceProperty, Array.Empty<object>());
        public static void ClearValue(ItemsControl control) => control.ClearValue(ItemsControl.ItemsSourceProperty);
        public static void Generic<T>(ItemsControl control) => control.ItemsSource = Array.Empty<T>();
        public static void Ref(ItemsControl control, ref int count) => control.ItemsSource = new object[count++];
        public static void In(ItemsControl control, in int count) => control.ItemsSource = new object[count];
        public static void Out(ItemsControl control, out int count)
        {
            count = 0;
            control.ItemsSource = new object[count];
        }

        public sealed class Nested
        {
            public static void Write(ItemsControl control) => control.ItemsSource = Array.Empty<object>();
        }

        public interface IWrite
        {
            void Write(ItemsControl control);
        }

        public sealed class Implementation : IWrite
        {
            void IWrite.Write(ItemsControl control) => control.ItemsSource = Array.Empty<object>();
        }

        public static async Task Async(ItemsControl control)
        {
            await Task.Yield();
            control.ItemsSource = Array.Empty<object>();
        }

        public static IEnumerable<int> Iterator(ItemsControl control)
        {
            control.ItemsSource = Array.Empty<object>();
            yield return 1;
        }

        public static Func<string, CancellationToken, Task> InterfaceGroup(IImageSessionService alias) => alias.RefreshFolderAsync;
        public static Func<string, BrowserSortOrder, CancellationToken, Task> ConcreteGroup(ImageSessionService alias) => alias.RefreshFolderAsync;
        public static string? SelectedThroughAlias(object alias) => ((BrowserWindow)alias).SelectedPath;
        public static BrowserSelection SelectionThroughAlias(object alias) => ((ImageSessionService)alias).Selection;
        public static Func<BrowserSelection> Captured(ImageSessionService session) => () => session.Selection;
        public static Func<BrowserSelection> Anonymous(ImageSessionService session) => delegate { return session.Selection; };
        public static BrowserSelection Local(ImageSessionService session)
        {
            return Read();
            BrowserSelection Read() => session.Selection;
        }

        public static Func<ItemsControl, Task> AnonymousAsync() => async control =>
        {
            await Task.Yield();
            control.ItemsSource = Array.Empty<object>();
        };

        public static object AnonymousObject() => new { ThumbnailRows = 1, ClearFolder = 2 };
        public static (int ThumbnailRows, int ClearFolder) NamedTuple() => (1, 2);
        public static int Deconstruction()
        {
            var (ThumbnailRows, _) = NamedTuple();
            return ThumbnailRows;
        }
        public static bool Pattern(object value) => value is int ThumbnailRows && ThumbnailRows > 0;
        public static bool OutVariable(string value) => int.TryParse(value, out int ClearFolder) && ClearFolder > 0;
        public static int PrimaryParameter() => new Primary(1).Value;
        public static int EnumMember() => (int)Unrelated.ClearFolder;
        public static string NameOf(BrowserWindow window) => nameof(window.SelectedPath);
        public static string InterpolationFormat(int count) => $$"""{{count:window.SelectedPath ThumbnailRows .ItemsSource = ClearFolder}}""";
        public static string? UnrelatedPath(FileBrowser fileBrowser) => fileBrowser.SelectedPath;
        public static string? PublishedPath(PublishedListing published) => published.SelectedPath;

        public sealed class Primary(int ThumbnailRows)
        {
            public int Value => ThumbnailRows;
        }

        public enum Unrelated { ClearFolder }

        public sealed record FileBrowser(string? SelectedPath);
    }
}
