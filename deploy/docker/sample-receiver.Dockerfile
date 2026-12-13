FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY .editorconfig Directory.Build.props Directory.Packages.props global.json ./
COPY src/HookRelay.Verification/HookRelay.Verification.csproj src/HookRelay.Verification/
COPY tools/HookRelay.SampleReceiver/HookRelay.SampleReceiver.csproj tools/HookRelay.SampleReceiver/

RUN dotnet restore tools/HookRelay.SampleReceiver/HookRelay.SampleReceiver.csproj

COPY src/HookRelay.Verification/ src/HookRelay.Verification/
COPY tools/HookRelay.SampleReceiver/ tools/HookRelay.SampleReceiver/
RUN dotnet publish tools/HookRelay.SampleReceiver/HookRelay.SampleReceiver.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish ./

USER $APP_UID
EXPOSE 8080

ENTRYPOINT ["dotnet", "HookRelay.SampleReceiver.dll"]

