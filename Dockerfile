# Online server for Render (or any host that runs Docker).
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Game.csproj Server.cs Main.cs ./
RUN dotnet publish Game.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:8.0
WORKDIR /app
COPY --from=build /app .
COPY index.html .
ENV PORT=10000
EXPOSE 10000
CMD ["dotnet", "Game.dll"]
