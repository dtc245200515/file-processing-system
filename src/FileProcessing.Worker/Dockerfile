FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/FileProcessing.Shared/FileProcessing.Shared.csproj src/FileProcessing.Shared/
COPY src/FileProcessing.Worker/FileProcessing.Worker.csproj src/FileProcessing.Worker/
RUN dotnet restore src/FileProcessing.Worker/FileProcessing.Worker.csproj

COPY src/FileProcessing.Shared/ src/FileProcessing.Shared/
COPY src/FileProcessing.Worker/ src/FileProcessing.Worker/
RUN dotnet publish src/FileProcessing.Worker/FileProcessing.Worker.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "FileProcessing.Worker.dll"]
