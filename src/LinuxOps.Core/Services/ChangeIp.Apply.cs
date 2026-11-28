using LinuxOps.Models;

namespace LinuxOps.Services;

public static partial class ChangeIp
{
    private static string ScheduleApply(HostConfig host, ChangeIpProbe probe, ChangeIpRequest request, CancellationToken ct)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var files = string.Join("\n", request.ReplaceFiles.Where(f => f.Length > 0).Distinct(StringComparer.Ordinal));
        var env = new Dictionary<string, string>
        {
            ["LINUXOPS_IFACE"] = probe.Interface,
            ["LINUXOPS_OLD_IP"] = host.Host.Trim(),
            ["LINUXOPS_NEW_IP"] = request.NewAddress.Trim(),
            ["LINUXOPS_PREFIX"] = request.Prefix.ToString(),
            ["LINUXOPS_GATEWAY"] = request.Gateway.Trim(),
            ["LINUXOPS_DNS"] = NormalizeDns(request.Dns),
            ["LINUXOPS_MANAGER"] = probe.Manager switch
            {
                NetManager.NetworkManager => "nmcli",
                NetManager.Netplan => "netplan",
                NetManager.Ifcfg => "ifcfg",
                NetManager.Interfaces => "interfaces",
                _ => "unsupported"
            },
            ["LINUXOPS_NM_CONN"] = probe.NmConnection,
            ["LINUXOPS_CONFIG"] = probe.ConfigFile,
            ["LINUXOPS_FILES"] = files,
            ["LINUXOPS_ROLLBACK_SEC"] = RollbackSeconds.ToString(),
            ["LINUXOPS_APPLY_DELAY"] = ApplyDelaySeconds.ToString(),
            ["LINUXOPS_UNIT"] = suffix,
            ["LINUXOPS_MASK"] = PrefixToMask(request.Prefix)
        };

        using var ssh = SshRunner.Connect(host);
        var action = new ActionDefinition { Id = "change-ip-apply", Privilege = "sudo/root", TimeoutSeconds = 120 };
        var result = ssh.Run("change-ip-schedule", ScheduleScript, 120, SshRunner.NeedsSudo(host, action), host, env, ct);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(FirstLine(result.StdErr) ?? FirstLine(result.StdOut) ?? $"exit {result.ExitCode}");
        var map = ParseKv(result.StdOut);
        if (map.GetValueOrDefault("ready") != "yes")
            throw new InvalidOperationException(map.GetValueOrDefault("error") ?? FirstLine(result.StdOut) ?? "хост не подтвердил подготовку");
        return suffix;
    }

    private static void CancelRollback(HostConfig host, string unitSuffix, CancellationToken ct)
    {
        var env = new Dictionary<string, string> { ["LINUXOPS_UNIT"] = unitSuffix };
        using var ssh = SshRunner.Connect(host);
        var action = new ActionDefinition { Id = "change-ip-cancel", Privilege = "sudo/root", TimeoutSeconds = 60 };
        var result = ssh.Run("change-ip-cancel", CancelScript, 60, SshRunner.NeedsSudo(host, action), host, env, ct);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(FirstLine(result.StdErr) ?? FirstLine(result.StdOut) ?? $"exit {result.ExitCode}");
    }

    private static string NormalizeDns(string dns)
        => string.Join(",", dns.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private const string ScheduleScript = """
        set -uo pipefail
        iface="$LINUXOPS_IFACE"; old="$LINUXOPS_OLD_IP"; new="$LINUXOPS_NEW_IP"
        prefix="$LINUXOPS_PREFIX"; gw="$LINUXOPS_GATEWAY"; dns="$LINUXOPS_DNS"
        manager="$LINUXOPS_MANAGER"; nm_conn="${LINUXOPS_NM_CONN:-}"; config="${LINUXOPS_CONFIG:-}"
        files="${LINUXOPS_FILES:-}"; rb="${LINUXOPS_ROLLBACK_SEC:-180}"; delay="${LINUXOPS_APPLY_DELAY:-5}"
        unit="${LINUXOPS_UNIT:-x}"; mask="${LINUXOPS_MASK:-}"
        die() { echo "error=$1"; exit 1; }

        # значения только из env (base64 через SshRunner) — повторная проверка формата
        case "$new" in ''|*[!0-9.]*) die "плохой новый IP" ;; esac
        case "$old" in ''|*[!0-9.]*) die "плохой старый IP" ;; esac
        case "$prefix" in ''|*[!0-9]*) die "плохой prefix" ;; esac
        case "$gw" in ''|*[!0-9.]*) die "плохой gateway" ;; esac
        case "$iface" in ''|*[!a-zA-Z0-9._-]*) die "плохой iface" ;; esac
        case "$unit" in ''|*[!a-zA-Z0-9]*) die "плохой unit" ;; esac
        case "$manager" in nmcli|netplan|ifcfg|interfaces) ;; *) die "менеджер не поддерживается" ;; esac
        case "$dns" in *[!0-9.,]*) die "плохой DNS" ;; esac
        case "$mask" in *[!0-9.]*) die "плохая маска" ;; esac

        work=/var/lib/linuxops/ip-change-$unit
        mkdir -p "$work"
        chmod 700 "$work"
        printf '%s\n' "$files" > "$work/files.list"
        # значения для apply.sh / rollback.sh — файлом с printf %q: имя соединения NM и путь могут быть с пробелами и кавычками,
        # подстановка sed-ом в текст скрипта такие ломала (а то и выполняла)
        {
          printf 'iface=%q\n' "$iface"; printf 'old=%q\n' "$old"; printf 'new=%q\n' "$new"
          printf 'prefix=%q\n' "$prefix"; printf 'gw=%q\n' "$gw"; printf 'dns=%q\n' "$dns"; printf 'mask=%q\n' "$mask"
          printf 'manager=%q\n' "$manager"; printf 'nm_conn=%q\n' "$nm_conn"; printf 'config=%q\n' "$config"
        } > "$work/vars"
        chmod 600 "$work/vars"

        # --- бэкап ---
        backup_file() {
          local f="$1" dest
          [ -f "$f" ] || return 0
          dest="$work/bak$(echo "$f" | sed 's|/|_|g')"
          cp -a "$f" "$dest"
          echo "$f|$dest" >> "$work/manifest"
        }
        : > "$work/manifest"
        case "$manager" in
          nmcli)
            [ -n "$nm_conn" ] || die "нет имени соединения NM"
            nmcli -g connection.uuid connection show id "$nm_conn" > "$work/nm.uuid" 2>/dev/null || true
            # файлы system-connections
            while IFS= read -r f; do
              [ -f "$f" ] && backup_file "$f"
            done < <(ls /etc/NetworkManager/system-connections/* 2>/dev/null || true)
            # NM с плагином ifcfg-rh (EL, обновлённые с 8) хранит профиль в network-scripts, а не в system-connections
            for f in /etc/sysconfig/network-scripts/ifcfg-*; do
              [ -f "$f" ] && backup_file "$f"
            done
            nmcli connection show id "$nm_conn" > "$work/nm.show" 2>/dev/null || true
            echo "$nm_conn" > "$work/nm.conn"
            ;;
          netplan)
            for f in /etc/netplan/*.yaml /etc/netplan/*.yml; do
              [ -f "$f" ] && backup_file "$f"
            done
            # netplan set пишет в свой файл — если его не было, откат должен его убрать
            [ -f /etc/netplan/70-netplan-set.yaml ] || : > "$work/netplan-set.new"
            ;;
          ifcfg)
            [ -n "$config" ] && backup_file "$config"
            ;;
          interfaces)
            backup_file /etc/network/interfaces
            for f in /etc/network/interfaces.d/*; do
              [ -f "$f" ] && backup_file "$f"
            done
            ;;
        esac
        while IFS= read -r f; do
          [ -z "$f" ] && continue
          backup_file "$f"
        done < "$work/files.list"
        backup_file /etc/hosts

        # --- скрипт отката ---
        cat > "$work/rollback.sh" <<'RB'
        #!/bin/bash
        set -uo pipefail
        work=WORK_DIR
        . "$work/vars"
        while IFS='|' read -r orig bak; do
          [ -z "$orig" ] && continue
          [ -f "$bak" ] && cp -a "$bak" "$orig"
        done < "$work/manifest"
        case "$manager" in
          nmcli)
            nmcli connection reload 2>/dev/null || true
            [ -n "$nm_conn" ] && nmcli connection up id "$nm_conn" 2>/dev/null || true
            ;;
          netplan)
            [ -f "$work/netplan-set.new" ] && rm -f /etc/netplan/70-netplan-set.yaml
            command -v netplan >/dev/null && netplan apply 2>/dev/null || true
            ;;
          ifcfg)
            if systemctl list-unit-files network.service >/dev/null 2>&1; then
              systemctl restart network 2>/dev/null || true
            else
              ifdown "$iface" 2>/dev/null || true; ifup "$iface" 2>/dev/null || true
            fi
            ;;
          interfaces)
            if systemctl list-unit-files networking.service >/dev/null 2>&1; then
              systemctl restart networking 2>/dev/null || true
            else
              ifdown "$iface" 2>/dev/null || true; ifup "$iface" 2>/dev/null || true
            fi
            ;;
        esac
        RB
        sed -i "s|WORK_DIR|$work|g" "$work/rollback.sh"
        chmod 700 "$work/rollback.sh"

        # --- скрипт применения ---
        cat > "$work/apply.sh" <<'AP'
        #!/bin/bash
        set -uo pipefail
        work=WORK_DIR
        . "$work/vars"
        # старый IP — как число целиком: точки буквально, по краям не цифра (иначе 192.168.0.18 задел бы и 192.168.0.188);
        # дважды — соседние вхождения через один символ
        old_re=$(printf '%s' "$old" | sed 's/\./\\./g')
        swap_ip() {
          sed -E -i -e "s/(^|[^0-9])${old_re}([^0-9]|\$)/\\1${new}\\2/g" -e "s/(^|[^0-9])${old_re}([^0-9]|\$)/\\1${new}\\2/g" "$1"
        }

        replace_in_files() {
          while IFS= read -r f; do
            [ -z "$f" ] && continue
            [ -f "$f" ] || continue
            swap_ip "$f"
          done < "$work/files.list"
        }

        case "$manager" in
          nmcli)
            dns_args=()
            IFS=',' read -ra ds <<< "$dns"
            for d in "${ds[@]}"; do
              [ -n "$d" ] && dns_args+=("$d")
            done
            nmcli connection modify id "$nm_conn" \
              ipv4.method manual \
              ipv4.addresses "${new}/${prefix}" \
              ipv4.gateway "$gw" \
              ipv4.dns "${dns_args[*]}" \
              ipv4.ignore-auto-dns yes
            replace_in_files
            nmcli connection up id "$nm_conn"
            ;;
          netplan)
            # правка YAML: адрес/шлюз/dns; перевод с dhcp
            for f in /etc/netplan/*.yaml /etc/netplan/*.yml; do
              [ -f "$f" ] || continue
              # убрать dhcp4: true → false для нашего iface-блока грубо по файлу
              sed -i "s/dhcp4:\\s*true/dhcp4: false/g; s/dhcp4:\\s*yes/dhcp4: false/g" "$f"
              if grep -qF -- "$old" "$f"; then
                swap_ip "$f"
              fi
            done
            # если старого адреса в yaml нет — дописать вручную сложно; пробуем netplan set
            if command -v netplan >/dev/null 2>&1; then
              netplan set "ethernets.${iface}.dhcp4=false" 2>/dev/null || true
              netplan set "ethernets.${iface}.addresses=[${new}/${prefix}]" 2>/dev/null || true
              netplan set "ethernets.${iface}.routes=[{\"to\":\"default\",\"via\":\"${gw}\"}]" 2>/dev/null || true
              # DNS
              dns_yaml=$(echo "$dns" | sed 's/,/", "/g; s/^/["/; s/$/"]/')
              netplan set "ethernets.${iface}.nameservers.addresses=${dns_yaml}" 2>/dev/null || true
            fi
            replace_in_files
            netplan apply
            ;;
          ifcfg)
            f="${config:-/etc/sysconfig/network-scripts/ifcfg-$iface}"
            [ -f "$f" ] || exit 1
            {
              grep -Ev '^(BOOTPROTO|IPADDR|PREFIX|NETMASK|GATEWAY|DNS1|DNS2|ONBOOT)=' "$f" || true
              echo "BOOTPROTO=none"
              echo "IPADDR=$new"
              echo "PREFIX=$prefix"
              echo "NETMASK=$mask"
              echo "GATEWAY=$gw"
              echo "ONBOOT=yes"
              i=1
              IFS=',' read -ra ds <<< "$dns"
              for d in "${ds[@]}"; do
                [ -n "$d" ] || continue
                echo "DNS$i=$d"
                i=$((i+1))
                [ "$i" -gt 2 ] && break
              done
            } > "$f.new"
            mv "$f.new" "$f"
            replace_in_files
            if systemctl list-unit-files network.service >/dev/null 2>&1; then
              systemctl restart network
            else
              ifdown "$iface" 2>/dev/null || true
              ifup "$iface" 2>/dev/null || true
            fi
            ;;
          interfaces)
            # простая замена адреса и перевод dhcp→static в основном файле
            f=/etc/network/interfaces
            if grep -Eq "iface[[:space:]]+$iface[[:space:]]+inet[[:space:]]+dhcp" "$f"; then
              # заменить блок dhcp на static
              awk -v iface="$iface" -v addr="$new" -v pref="$prefix" -v gw="$gw" -v dns="$dns" '
                BEGIN { inblk=0 }
                $1=="iface" && $2==iface && $3=="inet" && $4=="dhcp" {
                  print "iface " iface " inet static"
                  print "    address " addr "/" pref
                  print "    gateway " gw
                  n=split(dns,a,","); for(i=1;i<=n;i++) if(a[i]!="") print "    dns-nameservers " a[i]
                  inblk=1; next
                }
                inblk && /^[[:space:]]/ { next }
                inblk && /^[^[:space:]]/ { inblk=0 }
                { print }
              ' "$f" > "$f.new" 2>/dev/null && mv "$f.new" "$f"
              rm -f "$f.new"
            fi
            swap_ip "$f"
            replace_in_files
            if systemctl list-unit-files networking.service >/dev/null 2>&1; then
              systemctl restart networking
            else
              ifdown "$iface" 2>/dev/null || true
              ifup "$iface" 2>/dev/null || true
            fi
            ;;
        esac
        AP
        # в текст скрипта — только путь (из проверенного unit); значения — из $work/vars
        sed -i "s|WORK_DIR|$work|g" "$work/apply.sh"
        chmod 700 "$work/apply.sh"

        command -v systemd-run >/dev/null 2>&1 || die "нет systemd-run — откат не поставить"

        # откат через 180 с
        systemd-run --unit="linuxops-ip-rb-$unit" --on-active="${rb}s" --timer-property=AccuracySec=1s /bin/bash "$work/rollback.sh" \
          || die "не удалось поставить таймер отката"

        # применение через несколько секунд (SSH успеет закрыться)
        systemd-run --unit="linuxops-ip-ap-$unit" --on-active="${delay}s" --timer-property=AccuracySec=1s /bin/bash "$work/apply.sh" \
          || die "не удалось поставить таймер применения"

        echo "ready=yes"
        echo "unit=$unit"
        echo "work=$work"
        exit 0
        """;

    private const string CancelScript = """
        set -uo pipefail
        unit="${LINUXOPS_UNIT:-}"
        case "$unit" in ''|*[!a-zA-Z0-9]*) echo "error=плохой unit"; exit 1 ;; esac
        systemctl stop "linuxops-ip-rb-$unit.timer" 2>/dev/null || true
        systemctl stop "linuxops-ip-rb-$unit.service" 2>/dev/null || true
        systemctl reset-failed "linuxops-ip-rb-$unit.service" 2>/dev/null || true
        systemctl reset-failed "linuxops-ip-rb-$unit.timer" 2>/dev/null || true
        # убрать бэкапы
        work=/var/lib/linuxops/ip-change-$unit
        rm -rf "$work"
        echo "canceled=yes"
        exit 0
        """;
}
