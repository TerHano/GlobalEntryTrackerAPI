FROM --platform=linux/amd64/v8 mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Development
WORKDIR /src
COPY ["GlobalEntryTrackerAPI/GlobalEntryTrackerAPI.csproj", "GlobalEntryTrackerAPI/"]
RUN dotnet restore "GlobalEntryTrackerAPI/GlobalEntryTrackerAPI.csproj"
COPY . .
WORKDIR "/src/GlobalEntryTrackerAPI"
RUN dotnet build "GlobalEntryTrackerAPI.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Development
RUN dotnet publish "GlobalEntryTrackerAPI.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "GlobalEntryTrackerAPI.dll"]
