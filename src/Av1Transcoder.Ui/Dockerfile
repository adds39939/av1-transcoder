FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY Av1Transcoder/Status.cs Av1Transcoder/
COPY Av1Transcoder.Ui/ Av1Transcoder.Ui/
# Restoring from just the project file first would leave out blazor.web.js, which .NET only adds if it sees .razor files.
RUN dotnet publish Av1Transcoder.Ui -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine
RUN apk add --no-cache tzdata
WORKDIR /app
COPY --from=build /app .
EXPOSE 8080
# Whichever container starts first sets the permissions of the volumes.
RUN install -d -m 777 /status /control
USER app
ENTRYPOINT ["dotnet", "Av1Transcoder.Ui.dll"]
