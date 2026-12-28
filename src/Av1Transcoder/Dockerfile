# Tools for HDR10+ and Dolby Vision, which ffmpeg can't carry over to AV1 on its own. Built on the
# same Ubuntu release as the ffmpeg image, so they can run in it.
FROM ubuntu:26.04 AS hdr-tools
RUN apt-get update \
    && apt-get install -y --no-install-recommends build-essential ca-certificates cargo cargo-c cmake curl git nasm pkg-config

ARG DOVI_TOOL_VERSION=2.3.5
ARG DOVI_TOOL_SHA256=4b4aec111b84c2784a39468d5c23261a54c3acd33dd6a46bcc1572bc46318f87
ARG HDR10PLUS_TOOL_VERSION=1.7.2
ARG HDR10PLUS_TOOL_SHA256=06385f37a639d61ba21d4be3150c863846933bc3b58110e094d8fc8f1c2249f2
RUN set -e; mkdir /tools; \
    fetch() { \
        curl -fsSL -o tool.tar.gz "https://github.com/quietvoid/$1/releases/download/$2/$1-$2-x86_64-unknown-linux-musl.tar.gz"; \
        echo "$3  tool.tar.gz" | sha256sum -c -; \
        tar -xzf tool.tar.gz -C /tools "./$1"; \
    }; \
    fetch dovi_tool "$DOVI_TOOL_VERSION" "$DOVI_TOOL_SHA256"; \
    fetch hdr10plus_tool "$HDR10PLUS_TOOL_VERSION" "$HDR10PLUS_TOOL_SHA256"

# The same two projects as libraries, for SVT-AV1-HDR to link in.
RUN set -e; \
    library() { \
        git -c advice.detachedHead=false clone -q --depth 1 -b "$2" "https://github.com/quietvoid/$1" "/$1"; \
        cd "/$1/$3"; \
        cargo cinstall --release --library-type staticlib --prefix /deps --libdir /deps/lib; \
    }; \
    library dovi_tool "$DOVI_TOOL_VERSION" dolby_vision; \
    library hdr10plus_tool "$HDR10PLUS_TOOL_VERSION" hdr10plus

ARG SVT_AV1_HDR_VERSION=v4.3.2
ARG SVT_AV1_HDR_COMMIT=d0b7bb6092628e8c3f2f13cf2abe485ec77c6cb4
RUN git -c advice.detachedHead=false clone -q --depth 1 -b "$SVT_AV1_HDR_VERSION" https://github.com/juliobbv-p/svt-av1-hdr /svt-av1-hdr \
    && test "$(git -C /svt-av1-hdr rev-parse HEAD)" = "$SVT_AV1_HDR_COMMIT" \
    && PKG_CONFIG_PATH=/deps/lib/pkgconfig cmake -S /svt-av1-hdr -B /build -DCMAKE_BUILD_TYPE=Release \
        -DBUILD_SHARED_LIBS=OFF -DBUILD_TESTING=OFF -DLIBDOVI_FOUND=1 -DLIBHDR10PLUS_RS_FOUND=1 \
    && cmake --build /build -j "$(nproc)" \
    && install -t /tools /svt-av1-hdr/Bin/Release/SvtAv1EncApp

COPY Av1Transcoder/fel-bake.cpp /
RUN g++ -std=c++20 -O3 -march=x86-64-v3 -Wall -Wextra -static-libstdc++ -static-libgcc \
        -I/deps/include /fel-bake.cpp -L/deps/lib -ldovi -o /tools/fel-bake

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev
COPY Directory.Build.props Directory.Packages.props ./
COPY Av1Transcoder/Av1Transcoder.csproj Av1Transcoder/
RUN dotnet restore Av1Transcoder -r linux-x64
COPY Av1Transcoder/*.cs Av1Transcoder/
RUN dotnet publish Av1Transcoder -c Release -r linux-x64 --no-restore -o /app

# Updating ffmpeg changes the encoder too, so quality and file sizes need checking again afterwards.
FROM lscr.io/linuxserver/ffmpeg:9.1-cli-ls96 AS cpu
ARG MKVTOOLNIX_VERSION=97.0-1build1
RUN apt-get update \
    && apt-get install -y --no-install-recommends mkvtoolnix="$MKVTOOLNIX_VERSION" \
    && rm -rf /var/lib/apt/lists/*
COPY --from=hdr-tools /tools/ /usr/local/bin/
COPY --from=build /app/Av1Transcoder /app/Av1Transcoder
# New volumes take their permissions from here, so the converter can write to them whichever user it runs as.
RUN install -d -m 777 /status /status/control
ENTRYPOINT ["/app/Av1Transcoder"]

# For ENCODER=gpu. It needs an Nvidia graphics card, and the driver comes from the computer it runs on.
FROM cpu AS gpu
ARG NVENCC_VERSION=9.45
ARG NVENCC_SHA256=b7ffcc3baeffad7d4ad48ee324ac242aa4f5b9b98e3c911bb3f4528c06ada05c
RUN set -e; \
    curl -fsSL -o /nvencc.deb "https://github.com/rigaya/NVEnc/releases/download/${NVENCC_VERSION}/nvencc_${NVENCC_VERSION}_amd64.deb"; \
    echo "$NVENCC_SHA256  /nvencc.deb" | sha256sum -c -; \
    apt-get update; \
    apt-get install -y --no-install-recommends /nvencc.deb; \
    rm -rf /nvencc.deb /var/lib/apt/lists/*
