#See https://aka.ms/containerfastmode to understand how Visual Studio uses this Dockerfile to build your images for faster debugging.

# The runtime the image runs on. The host targets several, so publish picks this one.
ARG DOTNET_VERSION="10.0"

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS base
WORKDIR /app
EXPOSE 80
EXPOSE 443

# The SDK global.json asks for, which builds every target.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG DOTNET_VERSION
WORKDIR /
COPY . .
WORKDIR "/src/BifrostQL.Host"
RUN dotnet publish "BifrostQL.Host.csproj" -c Release -f net${DOTNET_VERSION} -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "BifrostQL.Host.dll"]
