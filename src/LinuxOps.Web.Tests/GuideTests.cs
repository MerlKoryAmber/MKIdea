using System.Text.RegularExpressions;
using LinuxOps.Web.Services.Files;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Руководства внутри сервиса (0.7.49): что отдаётся и целы ли ссылки.</summary>
public class GuideTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "guide");

    [Theory]
    [InlineData("02-actions.jpg", "image/jpeg")]
    [InlineData("a.png", "image/png")]
    [InlineData("../admin-guide.html", null)]
    [InlineData("..\\x.jpg", null)]
    [InlineData("..jpg", null)]
    [InlineData("a.html", null)]
    [InlineData("a.svg", null)]
    public void Image_OnlyOurPictures(string name, string? type) => Assert.Equal(type, GuideFiles.Image(name));

    [Theory]
    [InlineData("user-guide.html")]
    [InlineData("admin-guide.html")]
    public void Guide_IsInBuild_WithWorkingLinksAndPictures(string file)
    {
        var html = File.ReadAllText(Path.Combine(Dir, file));
        var ids = Regex.Matches(html, "id=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        var links = Regex.Matches(html, "href=\"#([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(ids.Where(i => i.StartsWith('s')), links);
        foreach (Match m in Regex.Matches(html, "src=\"img/([^\"]+)\""))
        {
            Assert.NotNull(GuideFiles.Image(m.Groups[1].Value));
            Assert.True(File.Exists(Path.Combine(Dir, "img", m.Groups[1].Value)), m.Value);
        }
    }
}
