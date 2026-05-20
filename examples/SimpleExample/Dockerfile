# Build context must be the repo root (see docker-compose: context + dockerfile).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/OtelTailLogs/ src/OtelTailLogs/
COPY examples/SimpleExample/ examples/SimpleExample/

RUN dotnet publish examples/SimpleExample/SimpleExample.csproj \
    -c Release \
    -o /app \
    --verbosity minimal

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .

# Exit after N seconds is handled in-app via SIMPLE_EXAMPLE_RUN_SECONDS (see docker-compose).
ENTRYPOINT ["dotnet", "SimpleExample.dll"]
