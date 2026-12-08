# WebRTC APM для Linux x64

SoundFlow.Extensions.WebRtc.Apm 1.4.0 загружает библиотеку из
`runtimes/linux-x64/native`. Вариант из NuGet требует GLIBC_2.38
и GLIBCXX_3.4.32. Для Mint 21 используем тот же C API, собранный
на Ubuntu 22.04. Abseil линкуется статически. Лицензии входят в NOTICES.

Пересборка в чистом контейнере ubuntu:22.04 (amd64):

```sh
apt-get update
apt-get install -y --no-install-recommends git ca-certificates g++ pkg-config ninja-build python3-pip
pip3 install meson==1.5.2
git clone https://github.com/LSXPrime/webrtc-audio-processing.git
cd webrtc-audio-processing
git checkout --detach 79d02f87a74a173d29a5d4d814893d70262e05f9
sed -i 's/libwebrtc_audio_processing = library(/libwebrtc_audio_processing = shared_library(/' webrtc/modules/audio_processing/meson.build
meson setup build --buildtype=release -Ddefault_library=static
ninja -C build -j4
strip --strip-unneeded -o libwebrtc-apm.so build/webrtc/modules/audio_processing/libwebrtc-audio-processing-2.so.1
```

Meson проверяет архивы зависимостей по SHA-256 из upstream-файла
`subprojects/abseil-cpp.wrap`. Готовый файл положить рядом с этим README.
