# Imagen de la app: se compila con el SDK y se ejecuta con el runtime de ASP.NET Core.
# Render la construye desde este repositorio cuando el pipeline lo indica.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/TsqlChatbot/TsqlChatbot.csproj src/TsqlChatbot/
RUN dotnet restore src/TsqlChatbot/TsqlChatbot.csproj
COPY src/ src/
RUN dotnet publish src/TsqlChatbot/TsqlChatbot.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# Npgsql carga libgssapi al conectar; sin ella deja un error en el log.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=0
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "TsqlChatbot.dll"]
