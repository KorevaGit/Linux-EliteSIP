#!/bin/bash
export DISPLAY=:5 XDG_RUNTIME_DIR=/run/user/1000 DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus XDG_CURRENT_DESKTOP=X-Cinnamon XDG_SESSION_TYPE=x11
mkdir -p ~/.local/share/EliteSIP
[ -f ~/.local/share/EliteSIP/settings.json ] || echo '{"Setup":{"IsCompleted":true},"Account":{"Username":"100","Domain":"127.0.0.1"}}' > ~/.local/share/EliteSIP/settings.json
exec cinnamon-session --session=mini --debug
