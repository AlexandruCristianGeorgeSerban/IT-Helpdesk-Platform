# Stage 1: Build & Publish
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project file first for optimal Docker layer caching
COPY ["IT Helpdesk Platform/IT Helpdesk Platform/IT Helpdesk Platform.csproj", "IT Helpdesk Platform/IT Helpdesk Platform/"]
RUN dotnet restore "IT Helpdesk Platform/IT Helpdesk Platform/IT Helpdesk Platform.csproj"

# Copy full web application source and publish in Release mode
COPY ["IT Helpdesk Platform/IT Helpdesk Platform/", "IT Helpdesk Platform/IT Helpdesk Platform/"]
WORKDIR "/src/IT Helpdesk Platform/IT Helpdesk Platform"
RUN dotnet publish "IT Helpdesk Platform.csproj" -c Release -o /app/publish --no-restore

# Stage 2: Runtime (non-root)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# Create persistent directories and grant ownership to non-root container user ($APP_UID)
RUN mkdir -p /app/data /app/App_Data/uploads/tickets /app/wwwroot/uploads/avatars \
    && chown -R $APP_UID:$APP_UID /app

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    ConnectionStrings__DefaultConnection="Data Source=/app/data/helpdesk.db"

EXPOSE 8080

USER $APP_UID

ENTRYPOINT ["dotnet", "IT Helpdesk Platform.dll"]
