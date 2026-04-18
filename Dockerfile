FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

COPY GtaMapTelegramBot.csproj ./
RUN dotnet restore GtaMapTelegramBot.csproj

COPY . ./
RUN dotnet publish GtaMapTelegramBot.csproj \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    /p:PublishSingleFile=true \
    /p:IncludeNativeLibrariesForSelfExtract=true \
    -o /app/publish

FROM mcr.microsoft.com/playwright/dotnet:v1.59.0-noble AS runtime
WORKDIR /app

ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
COPY --from=build /app/publish ./

CMD ["./GtaMapTelegramBot"]
