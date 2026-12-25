FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy solution and project files first for Docker layer caching
COPY MarketDataApp.slnx ./
COPY MarketDataApp.Core/MarketDataApp.Core.csproj MarketDataApp.Core/
COPY MarketDataApp.DataAccess/MarketDataApp.DataAccess.csproj MarketDataApp.DataAccess/
COPY MarketDataApp.Business/MarketDataApp.Business.csproj MarketDataApp.Business/
COPY MarketDataApp.Presentation/MarketDataApp.Presentation.csproj MarketDataApp.Presentation/

RUN dotnet restore MarketDataApp.Presentation/MarketDataApp.Presentation.csproj

# Copy the rest of the source and publish
COPY . .
RUN dotnet publish MarketDataApp.Presentation/MarketDataApp.Presentation.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

COPY --from=build /app/publish .

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://0.0.0.0:10000

EXPOSE 10000

ENTRYPOINT ["dotnet", "MarketDataApp.Presentation.dll"]
