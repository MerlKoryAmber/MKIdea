using LinuxOps.Services;
using LinuxOps.Services.Projects;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Projects: какой реестр не ответил и почему (0.7.47).</summary>
public class RegistryErrorTests
{
    [Theory]
    [InlineData("The proxy tunnel request to proxy 'http://10.0.0.1:3128/' failed with status code '403'.\"", "прокси не пропустил запрос (403) — разрешён ли на нём этот адрес?")]
    [InlineData("The proxy tunnel request to proxy 'http://10.0.0.1:3128/' failed with status code '407'.\"", "прокси требует вход (407)")]
    public void ProxyRefusal_InRussian(string message, string expected) => Assert.Equal(expected, CveCheck.Reason(new HttpRequestException(message)));

    [Fact]
    public void NamesRegistry_Count_AndReason()
    {
        var f = Enumerable.Repeat(("NuGet", "HTTP 403 (api.nuget.org)"), 15).Append(("NuGet", "нет ответа за 60 с (api.nuget.org)")).Append(("npm", ""));
        Assert.Equal("последняя версия не получена для пакетов: 17 (NuGet — 16: HTTP 403 (api.nuget.org), нет ответа за 60 с (api.nuget.org); npm — 1: нет ответа) — на поиск уязвимостей не влияет",
            ProjectCheck.FailedText(f));
        Assert.Equal("", ProjectCheck.FailedText([]));
    }
}