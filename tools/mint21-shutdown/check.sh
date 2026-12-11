#!/bin/bash
# Выключение на Mint 21.3 с работающим EliteSIP.
#   tools/mint21-shutdown/check.sh [каталог программы, по умолчанию /opt/elitesip]
# GREEN — cinnamon-session прошёл END_SESSION; RED — выключение отменено
# (до 1.0.19: клиент XSMP Avalonia отвечал InteractDone(cancel_shutdown=True)).
set -u
root=$(cd "$(dirname "$0")/../.." && pwd)
app=$(realpath "${1:-/opt/elitesip}")
image=elitesip-mint21-shutdown
# Контекст сборки — только нужные файлы: весь репозиторий с bin/ слишком велик.
context=$(mktemp -d)
mkdir -p "$context/packaging/systemd" "$context/packaging/autostart" "$context/tools/mint21-shutdown"
cp "$root/packaging/systemd/elitesip.service" "$context/packaging/systemd/"
cp "$root/packaging/autostart/elitesip.desktop" "$context/packaging/autostart/"
cp -r "$root/tools/mint21-shutdown/stand" "$context/tools/mint21-shutdown/"
docker build -q -t "$image" -f "$root/tools/mint21-shutdown/Dockerfile" "$context" >/dev/null || exit 2
rm -rf "$context"
journal=$(mktemp -d)
docker rm -f "$image" >/dev/null 2>&1
docker run -d --rm --name "$image" --privileged --cgroupns=host -v /sys/fs/cgroup:/sys/fs/cgroup:rw \
  --tmpfs /run --tmpfs /run/lock -v "$app":/opt/elitesip:ro -v "$journal":/var/log/journal \
  -e container=docker "$image" >/dev/null || exit 2
verdict="RED: менеджер сеанса не дошёл до END_SESSION за 60 с"
for _ in $(seq 60); do
  sleep 1
  log=$(journalctl --directory="$journal" --no-pager -o cat 2>/dev/null | grep "^cinnamon-session")
  if grep -q "cancel_shutdown = True" <<<"$log"; then verdict="RED: клиент XSMP отменил выключение"; break; fi
  if grep -q "ending phase END_SESSION" <<<"$log"; then verdict="GREEN: END_SESSION пройден"; break; fi
done
docker rm -f "$image" >/dev/null 2>&1
journalctl --directory="$journal" --no-pager -o cat 2>/dev/null \
  | grep -E "^cinnamon-session.*(InteractDone|phase (QUERY_END|END_SESSION)|got EndSessionResponse)|^DRIVER" | sort -u
echo "$verdict"
[[ $verdict == GREEN* ]]
