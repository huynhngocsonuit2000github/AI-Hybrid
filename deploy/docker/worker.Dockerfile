FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/FactoryCentral.Domain/ src/FactoryCentral.Domain/
COPY src/FactoryCentral.Worker/ src/FactoryCentral.Worker/
RUN dotnet publish src/FactoryCentral.Worker/FactoryCentral.Worker.csproj -c Release -o /out --no-self-contained

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
RUN apt-get update && \
    apt-get install -y --no-install-recommends \
      openssh-server git bubblewrap curl ca-certificates jq nano unzip sudo procps && \
    rm -rf /var/lib/apt/lists/*

RUN useradd -m -s /bin/bash -u 1000 worker && \
    mkdir -p /var/run/sshd /workspace /opt/awm /home/worker/.ssh /home/worker/.codex /home/worker/.config && \
    chown -R worker:worker /workspace /home/worker/.ssh /home/worker/.codex /home/worker/.config && \
    chmod 700 /home/worker/.ssh

COPY --from=build /out /opt/awm
RUN printf '#!/bin/sh\nexec dotnet /opt/awm/FactoryCentral.Worker.dll "$@"\n' > /opt/awm/worker && \
    chmod +x /opt/awm/worker

WORKDIR /workspace
EXPOSE 2222
ENTRYPOINT ["/opt/awm/worker"]
