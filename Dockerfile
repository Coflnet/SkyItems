FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa AS build
WORKDIR /build
RUN git init dev && git -C dev remote add origin https://github.com/Coflnet/HypixelSkyblock.git && git -C dev fetch --depth=1 origin 18814e76d03b1848ac99b618e5860e4eae2e64df && git -C dev checkout --detach FETCH_HEAD
WORKDIR /build/sky
COPY SkyItems.csproj SkyItems.csproj
RUN dotnet restore -p:Configuration=Release
COPY . .
# The existing native image tests need the same library as the runtime.
RUN apt-get update \
    && apt-get install -y --no-install-recommends libfontconfig1 \
    && rm -rf /var/lib/apt/lists/*
RUN dotnet test --nologo
RUN dotnet publish -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:a84a78a01d38f9fe54058562a507c0fc24f9193625a4d3df124755a985d14d72
WORKDIR /app

COPY --from=build /app .

ENV ASPNETCORE_URLS=http://+:8000

# apt in the base image has CVE-2026-109518 (HIGH); upgrade it until the base image ships the fix.
RUN apt-get update \
    && apt-get install -y --no-install-recommends libfontconfig1 \
    && apt-get install -y --only-upgrade --no-install-recommends apt libapt-pkg6.0t64 libc6 libc-bin \
    && rm -rf /var/lib/apt/lists/*
RUN useradd --uid $(shuf -i 2000-65000 -n 1) app-user
USER app-user

ENTRYPOINT ["dotnet", "SkyItems.dll", "--hostBuilder:reloadConfigOnChange=false"]
