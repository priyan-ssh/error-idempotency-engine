FROM mcr.microsoft.com/dotnet/sdk:10.0 AS assets
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl python3
WORKDIR /assets
COPY scripts/setup-onnx-runtimes.sh scripts/
RUN bash scripts/setup-onnx-runtimes.sh --cpu-only

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
COPY --from=assets /assets/src/IdempotencyEngine.Data/Models src/IdempotencyEngine.Data/Models
COPY --from=assets /assets/src/IdempotencyEngine.Data/Runtimes src/IdempotencyEngine.Data/Runtimes
RUN dotnet publish src/IdempotencyEngine.Api/IdempotencyEngine.Api.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID
EXPOSE 5080
ENTRYPOINT ["dotnet", "IdempotencyEngine.Api.dll"]
