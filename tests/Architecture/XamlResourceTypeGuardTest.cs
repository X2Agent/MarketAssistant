using System.Xml;
using System.Xml.Linq;

namespace TestMarketAssistant.Architecture;

/// <summary>检查不能由数值资源赋值的 Thickness 属性，避免运行时 XAML 转换异常。</summary>
[TestClass]
public sealed class XamlResourceTypeGuardTest
{
    private static readonly string[] ThicknessProperties = ["Padding", "Margin", "BorderThickness"];

    [TestMethod]
    [TestCategory("Unit")]
    public void ThicknessProperties_ShouldNotUseDoubleSpacingResources()
    {
        var repositoryRoot = FindRepositoryRoot();
        var files = Directory
            .EnumerateFiles(Path.Combine(repositoryRoot, "src", "MarketAssistant.App"), "*.axaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        Assert.IsGreaterThan(0, files.Count, "未找到任何 AXAML 文件");

        var documents = files.Select(path => (Path: path, Document: XDocument.Load(path, LoadOptions.SetLineInfo))).ToList();
        var thicknessKeys = CollectKeys(documents, "Thickness");
        var doubleKeys = CollectKeys(documents, "Double");
        var violations = documents.SelectMany(document => FindMismatches(document.Path, document.Document, thicknessKeys, doubleKeys)).ToList();

        Assert.AreEqual(0, violations.Count,
            "以下 Thickness 属性误用了 double 资源；编译可能通过，但打开控件时会抛 InvalidCastException。\n"
            + string.Join("\n", violations));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void FindMismatches_DoubleResource_ShouldBeReported()
    {
        var document = XDocument.Parse("""
            <UserControl xmlns="https://github.com/avaloniaui"
                          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <UserControl.Resources>
                    <x:Double x:Key="SmallSpacing">8</x:Double>
                    <Thickness x:Key="SmallPadding">8</Thickness>
                </UserControl.Resources>
                <Border Padding="{StaticResource SmallSpacing}" Margin="{StaticResource SmallPadding}"/>
            </UserControl>
            """, LoadOptions.SetLineInfo);

        var violations = FindMismatches(
            "测试.axaml",
            document,
            new HashSet<string>(["SmallPadding"]),
            new HashSet<string>(["SmallSpacing"])).ToList();

        Assert.HasCount(1, violations);
        var violation = violations[0];
        StringAssert.Contains(violation, "Padding");
        StringAssert.Contains(violation, "SmallSpacing");
    }

    private static HashSet<string> CollectKeys(
        IEnumerable<(string Path, XDocument Document)> documents,
        string elementName)
    {
        return documents
            .SelectMany(document => document.Document.Descendants())
            .Where(element => element.Name.LocalName == elementName)
            .Select(element => element.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<string> FindMismatches(
        string path,
        XDocument document,
        ISet<string> thicknessKeys,
        ISet<string> doubleKeys)
    {
        foreach (var element in document.Descendants())
        {
            foreach (var property in ThicknessProperties)
            {
                var value = element.Attribute(property)?.Value;
                if (value is null || !value.StartsWith("{StaticResource ", StringComparison.Ordinal))
                    continue;

                var key = value["{StaticResource ".Length..].TrimEnd('}').Trim();
                if (doubleKeys.Contains(key) && !thicknessKeys.Contains(key))
                {
                    var line = ((IXmlLineInfo)element.Attribute(property)!).LineNumber;
                    yield return $"{Path.GetFileName(path)}:{line} {element.Name.LocalName}.{property} 使用 double 资源 {key}";
                }
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MarketAssistant.slnx")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("未能定位仓库根目录");
    }
}
