FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY .editorconfig Directory.Build.props Directory.Packages.props global.json ./
COPY src/HookRelay.Verification/HookRelay.Verification.csproj src/HookRelay.Verification/
COPY src/HookRelay.Core/HookRelay.Core.csproj src/HookRelay.Core/
COPY src/HookRelay.Infrastructure/HookRelay.Infrastructure.csproj src/HookRelay.Infrastructure/
COPY src/HookRelay.Worker/HookRelay.Worker.csproj src/HookRelay.Worker/

RUN dotnet restore src/HookRelay.Worker/HookRelay.Worker.csproj

COPY src/ src/
RUN dotnet publish src/HookRelay.Worker/HookRelay.Worker.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN mkdir -p /var/hookrelay/dpkeys && chown -R "$APP_UID:$APP_UID" /var/hookrelay/dpkeys

COPY --from=build /app/publish ./

USER $APP_UID
EXPOSE 8081

ENTRYPOINT ["dotnet", "HookRelay.Worker.dll"]

