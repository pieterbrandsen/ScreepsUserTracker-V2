# Base stage (runtime environment)
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS base
WORKDIR /app
ENV TZ=Europe/Amsterdam

# Build stage (compiles the code)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

# Every csproj in the console's project graph, before restore. With only the console's own csproj
# here, restore could not resolve UserTrackerShared, so the restore that mattered happened later
# during the compile - which sits after `COPY . .` and is therefore thrown away by any source edit.
# Restoring here, against a package cache that survives between builds, means a source-only change
# reuses this layer instead of fetching every package again.
COPY ["UserTrackerConsole/UserTrackerConsole.csproj", "UserTrackerConsole/"]
COPY ["UserTrackerShared/UserTrackerShared.csproj", "UserTrackerShared/"]
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore "./UserTrackerConsole/UserTrackerConsole.csproj"

COPY . .

# Declared here rather than in the stages above so the layers before this point are identical for
# every tracker and are shared between their builds. It cannot move any later: APP_CONFIG_FILE is
# an MSBuild property, not a runtime setting - the <AppConfig> conditions in UserTrackerConsole.csproj
# use it to choose which App.*.config is baked in as UserTrackerConsole.dll.config, which is what
# ConfigurationManager.AppSettings reads. Nothing in the C# ever looks at the variable.
ARG APP_CONFIG_FILE=App.Live.config
ENV APP_CONFIG_FILE=${APP_CONFIG_FILE}

WORKDIR "/src/UserTrackerConsole"

# publish compiles on its own. The `dotnet build` that used to run first compiled the whole graph a
# second time into /app/build, which nothing ever copied out: 322.6 MB of layer per build against
# 33 MB for the publish that actually ships, and 73 cached copies of it - 23.5 GB, 76% of the build
# cache. The working directory matters here, because the <AppConfig> conditions test
# Exists('App.*.config') relative to the project.
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish "./UserTrackerConsole.csproj" -c "$BUILD_CONFIGURATION" -o /app/publish /p:UseAppHost=false

# Final runtime stage
FROM base AS final
WORKDIR /app
ARG APP_CONFIG_FILE=App.Live.config
ENV APP_CONFIG_FILE=${APP_CONFIG_FILE}
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "UserTrackerConsole.dll"]
