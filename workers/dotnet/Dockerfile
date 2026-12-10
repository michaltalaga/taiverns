# The peon as a Docker image, taiverns/worker (DESIGN.md, "The peon in Docker"; CONTEXT.md, decision 46): the worker's single-file
# executable for Linux, the one each .NET release attaches, on Ubuntu 26.04. A release builds it for linux/amd64 and linux/arm64.
#
# It is built from a folder that holds the executables under their release names, taiverns-linux-x64 and taiverns-linux-arm64. A build
# for one platform needs only that platform's file:
#   dotnet publish workers/dotnet/Taiverns.Worker -c Release -r linux-x64 -o <publish folder>
#   copy <publish folder>/Taiverns.Worker to <folder>/taiverns-linux-x64
#   docker build -f workers/dotnet/Dockerfile -t taiverns-worker <folder>
#
# Run it with one volume, /data, which keeps everything the peon keeps on a machine: its key, from a join link or pairing; the model
# cache; and its plugins' engines. Publish its page to the host's localhost alone, and hand it the GPU: --gpus all for NVIDIA's (with
# the NVIDIA Container Toolkit), --device /dev/dri for AMD's or Intel's.
#   docker run -it --rm --gpus all -h $(hostname) -v taiverns:/data -p 127.0.0.1:8790:8790 <image> worker join <join link>
#   docker run -d --restart unless-stopped --gpus all -v taiverns:/data -p 127.0.0.1:8790:8790 <image>

# Each platform's executable, picked by the platform being built; BuildKit builds only the stage it needs.
FROM scratch AS amd64
COPY taiverns-linux-x64 /taiverns

FROM scratch AS arm64
COPY taiverns-linux-arm64 /taiverns

FROM ${TARGETARCH} AS executable

# Ubuntu 26.04, for its C library: the Linux builds of stable-diffusion.cpp that the stable-diffusion-cpp plugin downloads were built
# on it, and need glibc 2.43 or newer (CONTEXT.md, decision 41).
FROM ubuntu:26.04

LABEL org.opencontainers.image.title="taiverns/worker" \
      org.opencontainers.image.description="The peon of tAIverns: it takes AI jobs from the tAIverns it serves and runs them on its machine's GPU." \
      org.opencontainers.image.licenses="MIT"

# The executable carries the .NET and ASP.NET Core runtimes, and needs no ICU. What it needs of the system:
#   ca-certificates, and with it OpenSSL, for HTTPS;
#   libgomp1, OpenMP's runtime, which stable-diffusion.cpp's Linux builds link to;
#   libvulkan1, the Vulkan loader, through which the peon finds a GPU that isn't NVIDIA's, and which Vulkan's engine builds load;
#   mesa-vulkan-drivers, the Vulkan drivers for AMD's and Intel's GPUs (radv, anv), handed to the container with --device /dev/dri;
#   libx11-6 and libxext6, which NVIDIA's Vulkan driver links to. The NVIDIA Container Toolkit brings that driver into the container,
#   with NVML and CUDA's, from the host's.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates libgomp1 libvulkan1 mesa-vulkan-drivers libx11-6 libxext6 \
    && rm -rf /var/lib/apt/lists/*

COPY --from=executable --chmod=755 /taiverns /app/taiverns

# Everything the peon keeps goes in the volume /data:
#   its local application data is /data, so its key is in /data/taiverns/worker.json, the plugins it turns on in
#   /data/taiverns/plugins.json, and its model cache in /data/taiverns/worker;
#   its plugins' engines go beside its executable, in /app/engines, which leads to /data/taiverns/engines.
# A named volume starts with what the image has at /data; a folder of the host's, mounted there, starts empty, and the peon then makes
# /data/taiverns/engines itself, as the local application data's folder for engines.
ENV XDG_DATA_HOME=/data
RUN mkdir -p /data/taiverns/engines && ln -s /data/taiverns/engines /app/engines
VOLUME /data

# The NVIDIA Container Toolkit brings in the host's driver for what is listed: NVML (utility), CUDA (compute), and Vulkan (graphics).
ENV NVIDIA_DRIVER_CAPABILITIES=compute,utility,graphics

# The peon's page listens on every address of the container, so that a port published to the host reaches it: in a container, localhost
# is the container's own. It still answers only requests addressed to localhost, so publish it to the host's localhost alone:
# -p 127.0.0.1:8790:8790.
ENV TAIVERNS_UI_ADDRESS=0.0.0.0
EXPOSE 8790

ENTRYPOINT ["/app/taiverns"]
CMD ["worker"]
