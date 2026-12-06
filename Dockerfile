FROM mcr.microsoft.com/playwright/dotnet:v1.64.1-noble AS build
WORKDIR /src
COPY HuggingFaceKeepAlive.csproj ./
RUN dotnet restore
COPY Program.cs HuggingFaceVisitService.cs ./
RUN dotnet publish HuggingFaceKeepAlive.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/playwright/dotnet:v1.64.1-noble AS runtime
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "HuggingFaceKeepAlive.dll"]
