# build the dashboard
FROM --platform=$BUILDPLATFORM node:20-alpine AS ui
WORKDIR /ui
COPY dashboard/package*.json ./
RUN npm ci
COPY dashboard/ ./
RUN npx vite build --outDir dist --emptyOutDir

# publish the collector
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY . .
RUN arch=$([ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64) \n && dotnet publish src/Seerlens.Collector -c Release -a $arch -o /app
COPY --from=ui /ui/dist /app/ui

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/eladser/seerlens"
WORKDIR /app
COPY --from=build /app ./
RUN mkdir -p /data
ENV SEERLENS_URL=http://0.0.0.0:5005
ENV SEERLENS_DB=/data/seerlens.db
ENV SEERLENS_SETTINGS=/data/seerlens-settings.json
ENV SEERLENS_EVALS_DIR=/data/evals
EXPOSE 5005
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "Seerlens.Collector.dll"]
