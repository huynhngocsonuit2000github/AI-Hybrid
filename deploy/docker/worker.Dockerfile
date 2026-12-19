FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/FactoryCentral.Domain/ src/FactoryCentral.Domain/
COPY src/FactoryCentral.Worker/ src/FactoryCentral.Worker/
RUN dotnet publish src/FactoryCentral.Worker/FactoryCentral.Worker.csproj -c Release -o /out --no-self-contained

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
RUN apt-get update && \
    apt-get install -y --no-install-recommends \
      openssh-server git bubblewrap curl ca-certificates jq nano unzip sudo procps \
      libnss3 libnspr4 libatk1.0-0 libatk-bridge2.0-0 libdrm2 libdbus-1-3 libxcb1 libxkbcommon0 \
      libx11-6 libxcomposite1 libxdamage1 libxext6 libxfixes3 libxrandr2 libgbm1 libpango-1.0-0 libcairo2 libatspi2.0-0 && \
    (apt-get install -y --no-install-recommends libglib2.0-0t64 libcups2t64 libasound2t64 || \
     apt-get install -y --no-install-recommends libglib2.0-0 libcups2 libasound2) && \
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
