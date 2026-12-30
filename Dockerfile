FROM --platform=$BUILDPLATFORM node:22-bookworm-slim AS frontend
WORKDIR /frontend
COPY frontend/package*.json ./
RUN npm ci --no-audit --no-fund
COPY frontend/index.html frontend/tsconfig.json frontend/vite.config.ts ./
COPY frontend/public/ public/
COPY frontend/src/ src/
RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG TARGETARCH
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY src/DocuMind.Domain/*.csproj src/DocuMind.Domain/
COPY src/DocuMind.Application/*.csproj src/DocuMind.Application/
COPY src/DocuMind.Infrastructure/*.csproj src/DocuMind.Infrastructure/
COPY src/DocuMind.API/*.csproj src/DocuMind.API/
RUN dotnet restore src/DocuMind.API/DocuMind.API.csproj -a "$TARGETARCH"
COPY src/ src/
RUN dotnet publish src/DocuMind.API/DocuMind.API.csproj -c Release -a "$TARGETARCH" --no-self-contained --no-restore -o /publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
RUN apt-get update && apt-get install -y --no-install-recommends \
    curl poppler-utils tesseract-ocr tesseract-ocr-eng tesseract-ocr-urd tesseract-ocr-ara \
    && rm -rf /var/lib/apt/lists/*
ENV Ocr__Enabled=true
WORKDIR /app
COPY --from=build /publish/ ./
COPY --from=frontend /frontend/dist/ ./wwwroot/app/
COPY deploy/release.py deploy/status.py deploy/test_release.py deploy/documind.conf deploy/backup.sh deploy/export-swagger.sh /release/
USER app
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=8s --start-period=30s --retries=4 \
    CMD ["curl", "-fsS", "http://127.0.0.1:8080/health"]
ENTRYPOINT ["dotnet", "DocuMind.API.dll"]
