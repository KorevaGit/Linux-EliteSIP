#!/bin/bash
# Через 25 с после загрузки просит менеджер сеанса выключить машину без вопроса.
sleep 25
systemd-inhibit --list --no-pager | sed 's/^/DRIVER: /'
echo "DRIVER: RequestShutdown"
runuser -u op -- env DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus gdbus call --session \
  --dest org.gnome.SessionManager --object-path /org/gnome/SessionManager --method org.gnome.SessionManager.RequestShutdown
