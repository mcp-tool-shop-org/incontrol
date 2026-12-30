using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace InControl.UITests;

/// <summary>
/// Cross-platform static checks enforcing accessibility, contrast, target-size,
/// streaming-throttle, site theme, and workflow hardening invariants across
/// InControl's XAML, code-behind, Astro site, and GitHub Actions workflows.
/// </summary>
public class XamlAccessibilityTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string AppRoot = Path.Combine(RepoRoot, "src", "InControl.App");
    private static readonly string SiteRoot = Path.Combine(RepoRoot, "site");
    private static readonly string GithubRoot = Path.Combine(RepoRoot, ".github");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "InControl.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "Could not find InControl.sln above " + AppContext.BaseDirectory);
        return dir!.FullName;
    }

    private static string ReadRepoFile(string relativePath)
    {
        var path = Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), "Missing file: " + path);
        return File.ReadAllText(path);
    }

    private static IEnumerable<string> AppXamlFiles()
    {
        return Directory.EnumerateFiles(AppRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                     && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .OrderBy(p => p, StringComparer.Ordinal);
    }

    private static IEnumerable<string> PageXamlFiles()
    {
        return Directory.EnumerateFiles(Path.Combine(AppRoot, "Pages"), "*.xaml", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.Ordinal);
    }

    private static IEnumerable<string> AppSourceFiles(string extension)
    {
        return Directory.EnumerateFiles(AppRoot, "*" + extension, SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                     && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .OrderBy(p => p, StringComparer.Ordinal);
    }

    private static string? Attr(XElement el, string localName)
    {
        return el.Attributes().FirstOrDefault(a => a.Name.LocalName == localName)?.Value;
    }

    private static string RelativeToRepo(string fullPath) => Path.GetRelativePath(RepoRoot, fullPath);

    [Fact]
    public void All_IconOnlyButtons_HaveAccessibleName_OrAllowlistedStyle()
    {
        var violations = new List<string>();

        foreach (var file in AppXamlFiles())
        {
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var button in doc.Descendants().Where(e => e.Name.LocalName == "Button"))
            {
                if (!string.IsNullOrWhiteSpace(Attr(button, "Content")))
                    continue;

                var hasText = button.Descendants().Any(d =>
                    d.Name.LocalName == "TextBlock" && !string.IsNullOrWhiteSpace(Attr(d, "Text")));
                if (hasText)
                    continue;

                var name = Attr(button, "AutomationProperties.Name") ?? Attr(button, "Name");
                var style = Attr(button, "Style") ?? string.Empty;
                var hasAutoName = button.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.Name" && !string.IsNullOrWhiteSpace(a.Value));
                var allowlistedStyle = style.Contains("PageBackButtonStyle", StringComparison.Ordinal);

                if (!hasAutoName && !allowlistedStyle)
                {
                    var nameLabel = name ?? "<unnamed>";
                    violations.Add($"{RelativeToRepo(file)} Button ({nameLabel}) missing AutomationProperties.Name");
                }
            }
        }

        Assert.True(violations.Count == 0, "Icon-only buttons without accessible names:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void All_InputsAndLists_HaveAccessibleLabels()
    {
        var targetControls = new HashSet<string>(StringComparer.Ordinal)
        {
            "ToggleSwitch", "ComboBox", "Slider", "TextBox", "AutoSuggestBox", "ListView"
        };

        var violations = new List<string>();

        foreach (var file in AppXamlFiles())
        {
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var control in doc.Descendants().Where(e => targetControls.Contains(e.Name.LocalName)))
            {
                var hasHeaderAttr = !string.IsNullOrWhiteSpace(Attr(control, "Header"));
                var hasHeaderElem = control.Elements().Any(e => e.Name.LocalName == control.Name.LocalName + ".Header");
                var hasAutoName = control.Attributes().Any(a =>
                    a.Name.LocalName == "AutomationProperties.Name" && !string.IsNullOrWhiteSpace(a.Value));
                var hasLabeledBy = control.Attributes().Any(a =>
                    a.Name.LocalName == "AutomationProperties.LabeledBy" && !string.IsNullOrWhiteSpace(a.Value));

                if (!hasHeaderAttr && !hasHeaderElem && !hasAutoName && !hasLabeledBy)
                {
                    var xName = Attr(control, "Name") ?? "<anonymous>";
                    violations.Add($"{RelativeToRepo(file)} {control.Name.LocalName} ({xName}) missing label");
                }
            }
        }

        Assert.True(violations.Count == 0, "Unlabeled input/list controls:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Each_Page_HasExactlyOneLevel1Heading_AndAppBarHasNone()
    {
        var appBar = XDocument.Load(Path.Combine(AppRoot, "Controls", "AppBar.xaml"));
        var appBarLevel1 = appBar.Descendants().Count(e =>
            e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.HeadingLevel" && a.Value == "Level1"));
        Assert.Equal(0, appBarLevel1);

        foreach (var pageFile in PageXamlFiles())
        {
            var doc = XDocument.Load(pageFile);
            var level1Count = 0;

            foreach (var el in doc.Descendants())
            {
                var style = Attr(el, "Style") ?? string.Empty;
                var heading = el.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.HeadingLevel")?.Value;
                if (heading == "Level1" || style.Contains("PageTitleStyle", StringComparison.Ordinal))
                {
                    level1Count++;
                }
            }

            Assert.True(level1Count == 1, $"{RelativeToRepo(pageFile)} expected 1 Level1 heading, found {level1Count}");
        }
    }

    [Fact]
    public void DynamicStatusControls_DeclareLiveSetting()
    {
        var expected = new[]
        {
            "src/InControl.App/MainWindow.xaml",
            "src/InControl.App/Controls/OperationFeedback.xaml",
            "src/InControl.App/Controls/ExecutionIndicator.xaml",
            "src/InControl.App/Controls/RecoveryBanner.xaml",
            "src/InControl.App/Controls/StatusStrip.xaml",
            "src/InControl.App/Controls/LoadingOverlay.xaml"
        };

        foreach (var file in expected)
        {
            var content = ReadRepoFile(file);
            Assert.Matches(@"AutomationProperties\.LiveSetting=""(Polite|Assertive)""", content);
        }
    }

    [Fact]
    public void ThemeStyles_EnforceMinimum24pxTargets_AndAccessibleContrast()
    {
        var themeDoc = XDocument.Load(Path.Combine(AppRoot, "Resources", "InControlTheme.xaml"));

        foreach (var styleKey in new[] { "GhostButtonStyle", "StatusStripButtonStyle" })
        {
            var style = themeDoc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Style" && Attr(e, "Key") == styleKey);
            Assert.NotNull(style);

            foreach (var prop in new[] { "MinWidth", "MinHeight" })
            {
                var setter = style!.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "Setter" && Attr(e, "Property") == prop);
                Assert.NotNull(setter);
                Assert.True(double.TryParse(Attr(setter!, "Value"), out var value) && value >= 24.0,
                    $"{styleKey}.{prop} must be >= 24");
            }
        }

        foreach (var file in AppXamlFiles())
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("Foreground=\"White\"", text, StringComparison.Ordinal);
        }

        var forbiddenColors = new Regex(@"Colors\.(LimeGreen|Orange|Red|Gray)\b");
        foreach (var file in AppSourceFiles(".cs"))
        {
            var text = File.ReadAllText(file);
            Assert.False(forbiddenColors.IsMatch(text),
                $"{RelativeToRepo(file)} contains a hardcoded status Color instead of a theme brush");
        }
    }

    [Fact]
    public void InputComposer_UsesNaturalTabOrder_AndStrongBorder()
    {
        var xaml = ReadRepoFile("src/InControl.App/Controls/InputComposer.xaml");
        Assert.DoesNotContain("TabIndex=\"0\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("TabIndex=\"1\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("TabIndex=\"2\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ControlStrongStrokeColorDefaultBrush", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CommandPalette_TrapsFocus_AndClosesOnEscapeFromList()
    {
        var mainXaml = ReadRepoFile("src/InControl.App/MainWindow.xaml");
        Assert.Contains("TabFocusNavigation=\"Cycle\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("XYFocusKeyboardNavigation=\"Enabled\"", mainXaml, StringComparison.Ordinal);

        var paletteCode = ReadRepoFile("src/InControl.App/Controls/CommandPalette.xaml.cs");
        Assert.Contains("CommandsList.KeyDown", paletteCode, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamingCard_UsesPlainRun_AndConversationViewUnsubscribes()
    {
        var cardCode = ReadRepoFile("src/InControl.App/Controls/MessageCard.xaml.cs");
        Assert.Contains("_streamingRun", cardCode, StringComparison.Ordinal);
        Assert.Contains("_lastThinking", cardCode, StringComparison.Ordinal);

        var viewCode = ReadRepoFile("src/InControl.App/Controls/ConversationView.xaml.cs");
        Assert.Contains("card.Unloaded += OnMessageCardUnloaded", viewCode, StringComparison.Ordinal);
        Assert.Contains("card.SpeakRequested -= OnCardSpeakRequested", viewCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Site_MeetsThemeContrast_Accessibility_AndSecurityRequirements()
    {
        var css = ReadRepoFile("site/src/styles/starlight-custom.css");
        Assert.Contains(":root:not([data-theme='light'])", css, StringComparison.Ordinal);
        Assert.Contains(":root[data-theme='light']", css, StringComparison.Ordinal);
        Assert.Contains("#d1fae5", css, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#047857", css, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#064e3b", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?m)^:root\s*\{", css);

        var astroConfig = ReadRepoFile("site/astro.config.mjs");
        Assert.Contains("alt: ''", astroConfig, StringComparison.Ordinal);

        var siteConfig = ReadRepoFile("site/src/site-config.ts");
        Assert.Contains("text-decoration:underline", siteConfig, StringComparison.Ordinal);

        var packageJson = ReadRepoFile("site/package.json");
        Assert.Contains("\"@mcptoolshop/site-theme\": \"^2.4.2\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"check\": \"astro check\"", packageJson, StringComparison.Ordinal);

        var indexAstro = ReadRepoFile("site/src/pages/index.astro");
        Assert.Contains("event.key === 'Escape'", indexAstro, StringComparison.Ordinal);
        Assert.Contains("summary?.focus()", indexAstro, StringComparison.Ordinal);
        Assert.Contains("a[href^=\"#\"]", indexAstro, StringComparison.Ordinal);
    }

    [Fact]
    public void Workflows_AndDependabot_AreHardened()
    {
        var publish = ReadRepoFile(".github/workflows/publish.yml");
        Assert.Contains("NUGET_API_KEY: ${{ steps.nuget-login.outputs.NUGET_API_KEY }}", publish, StringComparison.Ordinal);
        Assert.Contains("--api-key \"$NUGET_API_KEY\"", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("--api-key \"${{", publish, StringComparison.Ordinal);

        var releaseSigned = ReadRepoFile(".github/workflows/release-signed.yml");
        Assert.Contains(@"^\d+\.\d+(\.\d+){0,2}$", releaseSigned, StringComparison.Ordinal);
        Assert.DoesNotContain("'${{ github.event.inputs.version }}'", releaseSigned, StringComparison.Ordinal);
        Assert.DoesNotContain("'${{ secrets.SIGNING_CERTIFICATE_PASSWORD }}'", releaseSigned, StringComparison.Ordinal);

        var ci = ReadRepoFile(".github/workflows/ci.yml");
        Assert.Contains("workflow_call:", ci, StringComparison.Ordinal);
        Assert.DoesNotContain("paths-ignore:", ci, StringComparison.Ordinal);
        Assert.Contains("codecov:", ci, StringComparison.Ordinal);
        Assert.Contains("needs: test", ci, StringComparison.Ordinal);
        Assert.Contains("test-linux:", ci, StringComparison.Ordinal);
        Assert.Contains("site-check:", ci, StringComparison.Ordinal);
        Assert.Contains("src/InControl.App/InControl.App.csproj", ci, StringComparison.Ordinal);
        Assert.Contains("tests/InControl.SoakTests/InControl.SoakTests.csproj", ci, StringComparison.Ordinal);
        Assert.Contains("tests/InControl.UITests/InControl.UITests.csproj", ci, StringComparison.Ordinal);
        Assert.Contains("npm audit --audit-level=moderate", ci, StringComparison.Ordinal);
        Assert.Contains("npm run check", ci, StringComparison.Ordinal);
        Assert.Contains("npm run build", ci, StringComparison.Ordinal);
        Assert.Contains("dotnet list InControl.sln package --vulnerable --include-transitive --format json", ci, StringComparison.Ordinal);

        var testJobStart = ci.IndexOf("  test:", StringComparison.Ordinal);
        var codecovJobStart = ci.IndexOf("  codecov:", StringComparison.Ordinal);
        Assert.True(testJobStart >= 0 && codecovJobStart > testJobStart);
        var testJobSection = ci.Substring(testJobStart, codecovJobStart - testJobStart);
        Assert.DoesNotContain("id-token: write", testJobSection, StringComparison.Ordinal);

        foreach (var releaseWf in new[] { "publish.yml", "release.yml", "release-portable.yml" })
        {
            var text = ReadRepoFile($".github/workflows/{releaseWf}");
            Assert.Contains("uses: ./.github/workflows/ci.yml", text, StringComparison.Ordinal);
            Assert.Contains("cancel-in-progress: false", text, StringComparison.Ordinal);
        }

        var pages = ReadRepoFile(".github/workflows/pages.yml");
        Assert.Contains("cancel-in-progress: false", pages, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes:", pages, StringComparison.Ordinal);
        Assert.Contains("cache: 'npm'", pages, StringComparison.Ordinal);

        foreach (var wf in new[] { "ci.yml", "pages.yml", "publish.yml", "release-portable.yml", "release-signed.yml", "release.yml", "scorecard.yml" })
        {
            var text = ReadRepoFile($".github/workflows/{wf}");
            var checkouts = Regex.Matches(text, @"actions/checkout@").Count;
            var noPersist = Regex.Matches(text, @"persist-credentials:\s*false").Count;
            Assert.Equal(checkouts, noPersist);
        }

        var dependabot = ReadRepoFile(".github/dependabot.yml");
        Assert.Contains("site-security:", dependabot, StringComparison.Ordinal);
        Assert.Contains("applies-to: security-updates", dependabot, StringComparison.Ordinal);
        Assert.Contains("FluentAssertions", dependabot, StringComparison.Ordinal);
        Assert.Contains("open-pull-requests-limit: 0", dependabot, StringComparison.Ordinal);
    }
}
