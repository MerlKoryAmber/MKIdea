using LinuxOps.Web.Services.Auth;
using LinuxOps.Web.Services.Guac;

namespace LinuxOps.Web.Services;

/// <summary>Браузер внутренней сети (Chromium в podman → VNC → guacd): белый список и буфер в ⚙, право <see cref="Perm.Browser"/>.</summary>
public sealed partial class WebSession
{
    public IReadOnlyList<string> BrowserAllowLines => BrowserAllowlist.Lines(_store);
    public string BrowserClipboard => BrowserAllowlist.Clipboard(_store);
    public bool BrowserEnabled => BrowserAllowLines.Count > 0;
    /// <summary>Избранное — только то, что сейчас проходит белый список.</summary>
    public IReadOnlyList<string> BrowserFavorites =>
        BrowserAllowlist.Favorites(_store).Where(f => BrowserAllowlist.Check(f, BrowserAllowLines).Ok).ToList();
    public IReadOnlyList<string> BrowserFavoritesRaw => BrowserAllowlist.Favorites(_store);

    /// <summary>Сохранить белый список, избранное и режим буфера (право «Настройки»).</summary>
    public string SetBrowserSettings(string allowText, string clipboard, string favoritesText)
    {
        if (!Allowed(Perm.Settings, "настройки: браузер")) return "Нет права «Настройки».";
        var lines = BrowserAllowlist.ParseLines(allowText);
        if (BrowserAllowlist.Validate(lines) is { } err) return err;
        var favs = BrowserAllowlist.ParseLines(favoritesText);
        foreach (var f in favs)
            if (BrowserAllowlist.Check(f, lines) is { Ok: false } c) return $"Избранное: {f} — {c.Why}";
        clipboard = clipboard is "paste" or "off" ? clipboard : "both";
        var text = string.Join("\n", lines);
        var favText = string.Join("\n", favs);
        var prev = _store.GetSetting(BrowserAllowlist.Key) ?? "";
        var prevFav = _store.GetSetting(BrowserAllowlist.FavoritesKey) ?? "";
        var prevCb = BrowserClipboard;
        if (text == prev.Replace("\r\n", "\n").Trim() && favText == prevFav && clipboard == prevCb) return "Без изменений.";
        _store.PutSetting(BrowserAllowlist.Key, text);
        _store.PutSetting(BrowserAllowlist.FavoritesKey, favText);
        _store.PutSetting(BrowserAllowlist.ClipboardKey, clipboard);
        _audit.Write(Who, "настройки: браузер",
            (lines.Count == 0 ? "белый список пуст (выключен)" : $"адресов {lines.Count}") + $", избранных {favs.Count}, буфер: " + BrowserAllowlist.ClipboardText(clipboard));
        return lines.Count == 0
            ? "Сохранено: белый список пуст — браузер выключен."
            : $"Сохранено: адресов {lines.Count}, буфер — {BrowserAllowlist.ClipboardText(clipboard)}.";
    }

    /// <summary>
    /// Открыть браузер: право <see cref="Perm.Browser"/> (из любого назначения, к хостам не привязано), адрес в белом списке, контейнер Chromium+VNC, пропуск guacd (vnc).
    /// null — отказ (причина в Notice). width/height — размер окна для Xvfb.
    /// </summary>
    public async Task<string?> OpenBrowser(string address, int width, int height, GuacTickets tickets, BrowserHost browsers, GuacLive live)
    {
        if (!Allowed(Perm.Browser, "браузер")) return null;
        var lines = BrowserAllowLines;
        if (lines.Count == 0)
        {
            ShowNotice("Адреса не заданы — белый список в ⚙ → «Браузер».");
            return null;
        }
        if (!BrowserAllowlist.TryParseUrl(address, out var uri, out var bad))
        { ShowNotice(bad); return null; }
        var url = uri.AbsoluteUri;
        var (ok, why) = BrowserAllowlist.Check(url, lines);
        if (!ok)
        {
            _audit.Write(Who, "браузер: отказ", why + ": " + url);
            ShowNotice(why);
            return null;
        }

        // пропуск заранее — имя контейнера и recording-name = его Id
        var p = new Dictionary<string, string>
        {
            ["recording-path"] = WebPaths.RecordingsDir,
            ["create-recording-path"] = "true"
        };
        var t = new GuacTicket
        {
            Login = User.Login,
            Who = Who,
            Protocol = "vnc",
            HostId = "browser",
            HostTitle = url,
            Params = p
        };
        p["recording-name"] = t.Id + ".guac";
        Recording(p, t);

        // предел сеансов — до podman run: контейнеры, что ещё стартуют или ждут подключения, тоже занимают место
        var limit = GuacLive.Limit(_store);
        if (!browsers.TryBeginStart(User.Login, limit, live.Count(User.Login)))
        {
            _audit.Write(Who, "сеанс: отказ — предел", $"уже {limit} одновременно");
            ShowNotice(GuacTunnel.LimitText(limit));
            return null;
        }
        BrowserInstance? inst;
        string startWhy;
        try { (inst, startWhy) = await browsers.StartAsync(t.Id, User.Login, url, width, height, lines); }
        finally { browsers.EndStart(User.Login); }
        if (inst is null)
        {
            _audit.Write(Who, "браузер: ошибка", $"{url}: {startWhy}");
            ShowNotice(startWhy);
            return null;
        }

        p["hostname"] = "127.0.0.1";
        p["port"] = inst.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        p["password"] = inst.Password;
        // буфер через guacd
        switch (BrowserClipboard)
        {
            case "paste":
                p["disable-copy"] = "true";
                break;
            case "off":
                p["disable-copy"] = "true";
                p["disable-paste"] = "true";
                break;
        }
        t.BrowserContainer = inst.Name;
        return tickets.Issue(t);
    }

    /// <summary>Отменить неиспользованный пропуск браузера (вкладку закрыли во время запуска) и убрать контейнер.</summary>
    public async Task CancelBrowser(string ticketId, GuacTickets tickets, BrowserHost browsers)
    {
        if (tickets.Take(ticketId, User.Login) is { BrowserContainer: { } name } t)
            await browsers.StopAsync(t.Id, name);
    }
}
