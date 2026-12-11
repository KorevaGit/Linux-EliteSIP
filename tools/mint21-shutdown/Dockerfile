# Стенд выключения Linux Mint 21.3: cinnamon-session 6.0.4, systemd 249 и logind
# в контейнере, EliteSIP запускается автозапуском и передаётся службе, как в
# установленном пакете. Сборка и запуск — check.sh.
FROM linuxmintd/mint21.3-amd64
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends cinnamon-session cinnamon-settings-daemon \
    cinnamon-desktop-data xvfb dbus-x11 libglib2.0-bin procps \
    libicu70 libssl3 libfontconfig1 libfreetype6 libx11-6 libxi6 libxss1 libxrandr2 libxcursor1 \
    libxext6 libxfixes3 libice6 libsm6 libpulse0 fonts-dejavu-core && rm -rf /var/lib/apt/lists/*
RUN useradd -m op && mkdir -m 1777 /tmp/.ICE-unix && mkdir -p /var/log/journal /usr/share/cinnamon-session/sessions \
 && printf '[Desktop Entry]\nType=Application\nName=dummy\nExec=sleep infinity\n' > /usr/share/applications/dummy.desktop \
 && printf '[Cinnamon Session]\nName=mini\nRequiredComponents=dummy;\n' > /usr/share/cinnamon-session/sessions/mini.session
COPY packaging/systemd/elitesip.service /usr/lib/systemd/user/elitesip.service
COPY packaging/autostart/elitesip.desktop /etc/xdg/autostart/elitesip.desktop
COPY tools/mint21-shutdown/stand/ /stand/
RUN install -m 0755 /stand/op-session.sh /stand/driver.sh /usr/local/bin/ \
 && install -m 0644 /stand/*.service /etc/systemd/system/ && systemctl enable xvfb op-session driver
CMD ["/sbin/init"]
