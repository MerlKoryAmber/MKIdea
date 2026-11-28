using System.Text.RegularExpressions;

namespace LinuxOps.Services;

public static partial class ChangeIp
{
    /// <summary>Разбор вывода скрипта проверки (и для модульных тестов).</summary>
    public static ChangeIpProbe ParseProbe(string stdout)
    {
        var map = ParseKv(stdout);
        if (map.TryGetValue("error", out var err) && err.Length > 0)
            return new ChangeIpProbe { Error = err };

        var manager = map.GetValueOrDefault("manager") switch
        {
            "nmcli" => NetManager.NetworkManager,
            "netplan" => NetManager.Netplan,
            "ifcfg" => NetManager.Ifcfg,
            "interfaces" => NetManager.Interfaces,
            _ => NetManager.Unsupported
        };

        var files = new List<IpFileHit>();
        foreach (var line in stdout.Replace("\r\n", "\n").Split('\n'))
        {
            if (!line.StartsWith("hit=", StringComparison.Ordinal)) continue;
            var body = line[4..];
            var parts = body.Split('|');
            if (parts.Length < 1 || parts[0].Length == 0) continue;
            var path = parts[0];
            var lines = parts.Length > 1 ? parts[1] : "";
            var defOn = parts.Length > 2 && parts[2] == "on";
            files.Add(new IpFileHit
            {
                Path = path,
                Lines = lines,
                Replace = defOn || string.Equals(path, "/etc/hosts", StringComparison.Ordinal)
            });
        }

        // /etc/hosts — всегда отдельной строкой, по умолчанию отмечен
        if (files.All(f => !string.Equals(f.Path, "/etc/hosts", StringComparison.Ordinal)))
        {
            // скрипт мог не найти IP в hosts — всё равно показать с галкой
        }
        else
        {
            foreach (var f in files.Where(f => string.Equals(f.Path, "/etc/hosts", StringComparison.Ordinal)))
                f.Replace = true;
        }

        int.TryParse(map.GetValueOrDefault("prefix"), out var prefix);
        var busy = map.GetValueOrDefault("new_busy");
        var status = busy == "yes" ? "busy" : busy == "no" ? "free" : "unknown";
        string? error = null;
        if (manager == NetManager.Unsupported)
            error = map.GetValueOrDefault("unsupported") is { Length: > 0 } u
                ? u
                : "Менеджер сети не распознан — смена IP не поддерживается.";
        else if (status == "busy")
            error = "Новый адрес отвечает на ping/arping — похоже, занят.";

        return new ChangeIpProbe
        {
            Manager = manager,
            ManagerText = ManagerLabel(manager),
            Interface = map.GetValueOrDefault("iface") ?? "",
            IsDhcp = map.GetValueOrDefault("method") == "dhcp",
            Address = map.GetValueOrDefault("address") ?? "",
            Prefix = prefix,
            Gateway = map.GetValueOrDefault("gateway") ?? "",
            Dns = map.GetValueOrDefault("dns") ?? "",
            NmConnection = map.GetValueOrDefault("nm_conn") ?? "",
            ConfigFile = map.GetValueOrDefault("config") ?? "",
            ArpingAvailable = map.GetValueOrDefault("arping") == "yes",
            Files = files,
            NewAddressStatus = status,
            Note = map.GetValueOrDefault("new_note") ?? "",
            Error = error
        };
    }

    public static Dictionary<string, string> ParseKv(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("hit=", StringComparison.Ordinal)) continue;
            var i = line.IndexOf('=');
            if (i > 0 && Regex.IsMatch(line[..i], "^[a-z_]+$")) map[line[..i]] = line[(i + 1)..];
        }
        return map;
    }

    private const string ProbeScript = """
        set -uo pipefail
        old="${LINUXOPS_OLD_IP:-}"
        new="${LINUXOPS_NEW_IP:-}"
        max="${LINUXOPS_GREP_MAX:-40}"
        secs="${LINUXOPS_GREP_SEC:-20}"
        die() { echo "error=$1"; exit 1; }
        case "$old" in ''|*[!0-9.]*) die "нет текущего IPv4 хоста" ;; esac

        # --- интерфейс с адресом подключения ---
        iface=""
        prefix=""
        while read -r line; do
          case "$line" in
            *[0-9]:*\ inet\ "$old"/*)
              iface=$(echo "$line" | awk '{print $2}' | tr -d ':')
              prefix=$(echo "$line" | awk '{print $4}' | sed -n "s|^$old/\\([0-9]\\+\\).*|\\1|p")
              ;;
          esac
        done < <(ip -o -4 addr show 2>/dev/null || true)
        if [ -z "$iface" ]; then
          # запасной разбор
          iface=$(ip -o -4 addr show 2>/dev/null | awk -v a="$old" '$0 ~ ("inet " a "/") {print $2; exit}' | tr -d ':')
          prefix=$(ip -o -4 addr show 2>/dev/null | awk -v a="$old" '$0 ~ ("inet " a "/") {split($4,p,"/"); print p[2]; exit}')
        fi
        [ -n "$iface" ] || die "интерфейс с адресом $old не найден"
        [ -n "$prefix" ] || prefix=24
        echo "iface=$iface"
        echo "address=$old"
        echo "prefix=$prefix"

        gw=$(ip -4 route show default 0.0.0.0/0 2>/dev/null | awk '{print $3; exit}')
        [ -n "$gw" ] || gw=$(ip -4 route show default 2>/dev/null | awk '{print $3; exit}')
        echo "gateway=${gw:-}"

        dns=""
        if [ -f /etc/resolv.conf ]; then
          dns=$(awk '/^nameserver / {print $2}' /etc/resolv.conf | paste -sd, -)
        fi
        echo "dns=${dns:-}"

        # --- менеджер сети ---
        manager=unsupported
        nm_conn=""
        config=""
        method=static

        if command -v nmcli >/dev/null 2>&1 && systemctl is-active --quiet NetworkManager 2>/dev/null; then
          manager=nmcli
          nm_conn=$(nmcli -t -f NAME,DEVICE connection show --active 2>/dev/null | awk -F: -v d="$iface" '$2==d {print $1; exit}')
          [ -n "$nm_conn" ] || nm_conn=$(nmcli -t -f NAME,DEVICE connection show 2>/dev/null | awk -F: -v d="$iface" '$2==d {print $1; exit}')
          ipm=$(nmcli -g IP4.METHOD device show "$iface" 2>/dev/null | head -1)
          case "$ipm" in auto|dhcp) method=dhcp ;; esac
          # DNS из NM, если есть
          # несколько значений nmcli -g отдаёт и строками, и через « | »
          nmdns=$(nmcli -g IP4.DNS device show "$iface" 2>/dev/null | tr '\n' ',' | sed 's/ *| */,/g; s/,,*/,/g; s/^,//; s/,$//')
          [ -n "$nmdns" ] && echo "dns=$nmdns" || true
          nmgw=$(nmcli -g IP4.GATEWAY device show "$iface" 2>/dev/null | head -1)
          [ -n "$nmgw" ] && echo "gateway=$nmgw" || true
        elif [ -d /etc/netplan ] && ls /etc/netplan/*.yaml /etc/netplan/*.yml >/dev/null 2>&1; then
          manager=netplan
          config=$(ls /etc/netplan/*.yaml /etc/netplan/*.yml 2>/dev/null | head -1)
          if grep -Eq "dhcp4:\s*(true|yes)" /etc/netplan/*.yaml /etc/netplan/*.yml 2>/dev/null; then
            # грубо: если в любом файле dhcp для нашего iface
            if grep -Rsl -- "$iface" /etc/netplan 2>/dev/null | head -1 >/dev/null; then
              if grep -E "dhcp4:\s*(true|yes)" $(grep -Rsl -- "$iface" /etc/netplan 2>/dev/null | head -1) >/dev/null 2>&1; then
                method=dhcp
              fi
            fi
          fi
        elif [ -d /etc/sysconfig/network-scripts ] && ls /etc/sysconfig/network-scripts/ifcfg-* >/dev/null 2>&1; then
          manager=ifcfg
          for f in /etc/sysconfig/network-scripts/ifcfg-*; do
            base=$(basename "$f")
            case "$base" in *:*|*.bak|*.rpmsave|*.rpmnew) continue ;; esac
            if grep -Eq "^DEVICE=['\"]?$iface['\"]?|^NAME=['\"]?$iface['\"]?" "$f" 2>/dev/null \
               || [ "$base" = "ifcfg-$iface" ]; then
              config="$f"
              if grep -Eq "^BOOTPROTO=['\"]?dhcp['\"]?" "$f"; then method=dhcp; fi
              break
            fi
          done
          [ -n "$config" ] || config="/etc/sysconfig/network-scripts/ifcfg-$iface"
        elif [ -f /etc/network/interfaces ]; then
          manager=interfaces
          config=/etc/network/interfaces
          if grep -Eq "iface[[:space:]]+$iface[[:space:]]+inet[[:space:]]+dhcp" /etc/network/interfaces \
             || grep -Eq "iface[[:space:]]+$iface[[:space:]]+inet[[:space:]]+dhcp" /etc/network/interfaces.d/* 2>/dev/null; then
            method=dhcp
          fi
        else
          echo "unsupported=не распознан менеджер сети (нет NetworkManager, netplan, ifcfg, interfaces)"
        fi

        echo "manager=$manager"
        echo "method=$method"
        echo "nm_conn=$nm_conn"
        echo "config=$config"

        # --- grep старого IP в /etc ---
        if command -v timeout >/dev/null 2>&1; then
          grepcmd=(timeout "$secs" grep -rIlw --binary-files=without-match -F -- "$old" /etc)
        else
          grepcmd=(grep -rIlw --binary-files=without-match -F -- "$old" /etc)
        fi
        n=0
        seen_hosts=0
        while IFS= read -r f; do
          [ -z "$f" ] && continue
          n=$((n+1))
          [ "$n" -gt "$max" ] && break
          lines=$(grep -nwF -- "$old" "$f" 2>/dev/null | cut -d: -f1 | paste -sd, -)
          def=off
          [ "$f" = "/etc/hosts" ] && { def=on; seen_hosts=1; }
          echo "hit=$f|$lines|$def"
        done < <("${grepcmd[@]}" 2>/dev/null || true)

        # hosts всегда отдельной строкой
        if [ "$seen_hosts" = 0 ]; then
          lines=$(grep -nwF -- "$old" /etc/hosts 2>/dev/null | cut -d: -f1 | paste -sd, -)
          echo "hit=/etc/hosts|${lines:-}|on"
        fi

        # --- arping / ping нового адреса ---
        if command -v arping >/dev/null 2>&1; then
          echo "arping=yes"
        else
          echo "arping=no"
          echo "new_note=arping нет на хосте — проверка занятости только через ping"
        fi
        if [ -n "$new" ] && [ "$new" != "$old" ]; then
          busy=no
          if command -v arping >/dev/null 2>&1; then
            if arping -c 2 -w 3 -I "$iface" "$new" >/dev/null 2>&1; then busy=yes; fi
          fi
          if [ "$busy" = "no" ]; then
            if ping -c 1 -W 2 "$new" >/dev/null 2>&1; then busy=yes; fi
          fi
          echo "new_busy=$busy"
          [ "$busy" = "yes" ] && echo "new_note=новый адрес отвечает — похоже, занят"
          [ "$busy" = "no" ] && echo "new_note=новый адрес не отвечает — свободен"
        fi
        exit 0
        """;
}
