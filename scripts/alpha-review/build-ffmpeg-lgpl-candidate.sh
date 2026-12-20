#!/bin/bash
set -euo pipefail
root=$(cygpath -u "$WEA_P0_ROOT")
cd "$root"
if ! command -v make >/dev/null || ! command -v nasm >/dev/null; then
    pacman -S --needed --noconfirm make mingw-w64-ucrt-x86_64-nasm
fi
pacman -Q mingw-w64-ucrt-x86_64-gcc mingw-w64-ucrt-x86_64-nasm make mingw-w64-ucrt-x86_64-zlib mingw-w64-ucrt-x86_64-dav1d mingw-w64-ucrt-x86_64-sdl3 mingw-w64-ucrt-x86_64-libusb
test "$(sha256sum ffmpeg-9.0.2.tar.xz | cut -d' ' -f1)" = 8c3850283eb25fa026482078a04051e0be17347b09ef81a0849bec15a96e002e
test ! -e ffmpeg-9.0.2 && test ! -e ffmpeg-build && test ! -e ffmpeg-install
tar xf ffmpeg-9.0.2.tar.xz
mkdir ffmpeg-build
cd ffmpeg-build
../ffmpeg-9.0.2/configure \
    --prefix="$root/ffmpeg-install" --target-os=mingw32 --arch=x86_64 --cc=gcc \
    --disable-static --enable-shared --disable-gpl --disable-nonfree --disable-version3 \
    --disable-autodetect --disable-programs --disable-doc --disable-avdevice --disable-swscale \
    --disable-avfilter --disable-network --disable-everything --disable-vulkan --disable-vdpau \
    --enable-zlib --enable-swresample --enable-libdav1d \
    --enable-decoder=h264,hevc,av1,vp8,vp9,libdav1d,pcm_s16le,opus,aac,flac,png \
    --enable-protocol=file --enable-demuxer=image2 --enable-parser=png \
    --enable-muxer=matroska,mp4,opus,flac,wav \
    --enable-d3d11va \
    --enable-hwaccel=h264_d3d11va,h264_d3d11va2,hevc_d3d11va,hevc_d3d11va2,av1_d3d11va,av1_d3d11va2,vp9_d3d11va,vp9_d3d11va2 \
    --extra-cflags=-O2 --extra-ldflags=-static-libgcc
grep -E '^#define (CONFIG_GPL|CONFIG_NONFREE|CONFIG_VERSION3|CONFIG_SHARED) ' config.h
grep -q '^#define CONFIG_GPL 0$' config.h
grep -q '^#define CONFIG_NONFREE 0$' config.h
grep -q '^#define CONFIG_VERSION3 0$' config.h
make -j6
make install
echo FFMPEG_LGPL_CANDIDATE_READY