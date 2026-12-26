# syntax=docker/dockerfile:1
ARG APP_SOURCE=build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/ToDoWizard.Server -c Release -o /out \
 && dotnet publish src/ToDoWizard.Web -c Release -o /client \
 && cp -r /client/wwwroot /out/site

FROM scratch AS ci
COPY .ci-publish/ /out/
FROM ${APP_SOURCE} AS selected

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=selected /out/ ./
ENV ASPNETCORE_HTTP_PORTS=8080 Web__Root=/app/site
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "ToDoWizard.Server.dll"]
