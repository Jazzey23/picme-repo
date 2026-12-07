FROM node:22-slim AS css-build
WORKDIR /src
COPY package.json package-lock.json tailwind.config.js ./
RUN npm ci
COPY Styles ./Styles
COPY Components ./Components
COPY wwwroot ./wwwroot
RUN npm run build:css

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet-build
WORKDIR /src
COPY Picme.csproj ./
RUN dotnet restore Picme.csproj
COPY . ./
COPY --from=css-build /src/wwwroot/css/app.css ./wwwroot/css/app.css
RUN dotnet publish Picme.csproj -c Release -o /app/publish --no-restore \
    && test -f /app/publish/wwwroot/_framework/blazor.web.js \
    && grep -q 'blazor\.web\.' /app/publish/Picme.staticwebassets.endpoints.json

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgomp1 ca-certificates \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=dotnet-build /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production
ENV PORT=8080
EXPOSE 8080

USER $APP_UID
ENTRYPOINT ["dotnet", "Picme.dll"]
