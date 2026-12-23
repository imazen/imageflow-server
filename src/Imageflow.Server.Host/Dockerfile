ARG SDK_VERSION=10.0.103
FROM mcr.microsoft.com/dotnet/sdk:${SDK_VERSION} AS build
ARG BUILD_CONFIGURATION=Release
ARG TAGGED_VERSION
WORKDIR /src
COPY global.json Directory.Build.props NuGet.config ./
COPY src/ src/
# The runtime image launches the managed DLL.
RUN dotnet publish src/Imageflow.Server.Host/Imageflow.Server.Host.csproj \
    -c "$BUILD_CONFIGURATION" -o /app/publish -p:PublishAot=false -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Imageflow.Server.Host.dll"]
