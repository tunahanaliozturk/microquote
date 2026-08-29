# One Dockerfile, two services. The optimized API and the baseline are built and run identically, so a
# difference between them is a difference in their code and not in how they were packaged.

FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
ARG PROJECT
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ ./src/

RUN dotnet publish "$PROJECT" -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime
ARG PROJECT
WORKDIR /app
COPY --from=build /app .

# Server GC, matching Directory.Build.props. A container quietly running workstation GC would report
# different tail latency than the benchmarks claim.
ENV DOTNET_gcServer=1 \
    DOTNET_TieredPGO=1 \
    ASPNETCORE_URLS=http://+:8080

# Resolved from the project path at build time so both services share this file.
ENV APP_DLL="${PROJECT}"
RUN APP_DLL="$(basename "$APP_DLL" .csproj).dll" && printf '%s' "$APP_DLL" > /app/.app-dll

EXPOSE 8080

ENTRYPOINT ["sh", "-c", "exec dotnet /app/$(cat /app/.app-dll)"]
