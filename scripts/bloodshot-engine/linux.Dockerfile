# Bloodshot's engine for a Linux peon (CONTEXT.md, decision 88): a whole small system, in which the peon builds a film and runs it, so that
# the peon's own machine needs nothing installed. bloodshot-engine.yml builds it and packs its files; the plugin (Plugins/Bloodshot) unpacks
# them and runs each film in them, in a sandbox.
#
#   /opt/bloodshot   Bloodshot's source at its tag, with the packages it uses
#   /opt/blood       the Blood compiler, and its standard library
#   /opt/wgpu        wgpu-native
FROM ubuntu:24.04

ARG BLOODSHOT
ENV DEBIAN_FRONTEND=noninteractive

# Clang 20, since Ubuntu 24.04's own can't compile Bloodshot. Mesa's drivers are for AMD's and Intel's GPUs, and for none at all; NVIDIA's come from the peon's machine.
RUN apt-get update -q && apt-get install -y -q --no-install-recommends \
    bubblewrap ca-certificates clang-20 curl ffmpeg fonts-dejavu-core fonts-liberation fonts-noto-core git glslc libc6-dev lld-20 mesa-vulkan-drivers pkg-config unzip \
    libavcodec-dev libavdevice-dev libavfilter-dev libavformat-dev libavutil-dev libcairo2-dev libdbus-1-dev libexif-dev libfontconfig-dev libfreetype-dev \
    libfribidi-dev libgl-dev libglu1-mesa-dev libharfbuzz-dev libicu-dev libpng-dev libswresample-dev libswscale-dev libvulkan-dev libwayland-dev libx11-dev \
    libxcb-randr0-dev libxcb1-dev libxkbcommon-dev zlib1g-dev

# The compiler and the packages as Bloodshot's own setup checks them, and wgpu-native as its own release takes it.
RUN set -eu; \
    git init -q /opt/bloodshot; cd /opt/bloodshot; \
    git fetch -q --depth 1 https://github.com/anomalyco/bloodshot "refs/tags/$BLOODSHOT"; \
    git checkout -q FETCH_HEAD; \
    url=$(grep -oE 'https://github\.com/gfx-rs/wgpu-native/[^ ]+linux-x86_64-release\.zip' .github/workflows/release.yml | head -1); \
    sha256=$(grep -A1 -F "$url" .github/workflows/release.yml | grep -oE '[0-9a-f]{64}' | head -1); \
    curl -fsSL --retry 3 -o /tmp/wgpu.zip "$url"; \
    echo "$sha256  /tmp/wgpu.zip" | sha256sum -c --quiet; \
    unzip -q /tmp/wgpu.zip -d /opt/wgpu; \
    BLOOD_CC=clang-20 WGPU_HOME=/opt/wgpu scripts/bloodshot setup --no-oidn; \
    mv .toolchain/blood-*/bin /opt/blood; \
    rm -rf .git .github .toolchain target docs perf changelog skills thorn.js /opt/wgpu/lib/libwgpu_native.so /tmp/* /root/.cache

# What Blood calls as its C compiler: Clang, with wgpu-native's header and library, which Blood clears from the environment.
RUN printf '#!/bin/sh\nexec clang-20 -Wno-unused-command-line-argument -I/opt/wgpu/include -L/opt/wgpu/lib "$@"\n' > /usr/local/bin/film-cc && chmod +x /usr/local/bin/film-cc

# Of the system, what building and running a film never reads, such as a library to link statically beside the shared one; each package's licence stays. Links are made relative, since these files are unpacked into a folder.
RUN set -eu; \
    apt-get purge -y -q --autoremove curl git unzip > /dev/null; \
    find /usr/share/doc -type f ! -name copyright -delete; \
    rm -rf /var/lib/apt /var/cache /var/log /usr/share/man /usr/share/info /usr/share/locale /usr/share/lintian; \
    find /usr/lib -name '*.a' | while read -r static; do if [ -e "${static%.a}.so" ]; then rm "$static"; fi; done; \
    find / -xdev -type l -lname '/*' ! -path '/proc/*' | while read -r link; do if [ -e "$link" ]; then ln -sfnr "$(readlink "$link")" "$link"; else rm "$link"; fi; done; \
    mkdir -p /film /cache /run /tmp
