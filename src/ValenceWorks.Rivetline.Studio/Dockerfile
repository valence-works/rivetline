FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS sdk

FROM sdk AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/ValenceWorks.Rivetline/ src/ValenceWorks.Rivetline/
COPY src/ValenceWorks.Rivetline.Studio/ src/ValenceWorks.Rivetline.Studio/
RUN dotnet restore src/ValenceWorks.Rivetline.Studio --locked-mode \
    && dotnet publish src/ValenceWorks.Rivetline.Studio -c Release --no-restore -o /studio

FROM sdk AS sample
WORKDIR /src
COPY Directory.Build.props ./
COPY examples/StudioHello/ examples/StudioHello/
RUN dotnet restore examples/StudioHello --locked-mode \
    && dotnet pack examples/StudioHello -c Release --no-restore -o /sample \
    && mv /sample/Nuplane.ImageBuilder.Examples.Hello.0.1.0-preview.2.nupkg /sample/nuplane.imagebuilder.examples.hello.0.1.0-preview.2.nupkg \
    && cp examples/StudioHello/Dockerfile /sample/Dockerfile

FROM sdk AS startup-host
WORKDIR /src
COPY Directory.Build.props ./
COPY examples/StudioStartupHost/ examples/StudioStartupHost/
RUN dotnet restore examples/StudioStartupHost --locked-mode \
    && dotnet build examples/StudioStartupHost -c Release --no-restore -o /startup-host

FROM docker.io/library/docker:29-cli@sha256:7033d6e9290fd5ef08d3844decb87257ec87670a62865d5be57f8fa10bbb3a08 AS docker
FROM ghcr.io/regclient/regctl:v0.12.0@sha256:bca3e56b307cc7eaae19b9d804a32254f00a042aaa9eabca9b786ac137494100 AS registry

FROM sdk AS worker
WORKDIR /app
COPY --from=docker /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker /usr/local/libexec/docker/cli-plugins/docker-buildx /usr/local/libexec/docker/cli-plugins/docker-buildx
COPY --from=registry /regctl /usr/local/bin/regctl
COPY src/ValenceWorks.Rivetline.Studio/licenses/regctl.txt /usr/share/licenses/regctl/LICENSE
COPY --from=build /studio/ .
COPY --from=sample /sample/ /sample/
COPY --from=startup-host /startup-host/CShells.Host.dll /sample/CShells.Host.dll
COPY examples/elsa-core/host-contracts/ /host-contracts/
COPY src/ValenceWorks.Rivetline.Studio/worker.sh /worker.sh
ENV ASPNETCORE_HTTP_PORTS=8080 RIVETLINE_STUDIO_WORKER=true DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=true
ENTRYPOINT ["/bin/bash", "/worker.sh"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:70aed2775011f119f2f2cca25a498b252db7bd67e6a683fd2b76ac729c21e784 AS studio
WORKDIR /app
COPY --from=build /studio/ .
ENV ASPNETCORE_HTTP_PORTS=8080
RUN mkdir /catalog-data /local-catalogs /catalog-reader && chown "$APP_UID" /catalog-data /local-catalogs /catalog-reader
USER $APP_UID
ENTRYPOINT ["dotnet", "ValenceWorks.Rivetline.Studio.dll"]

# The hosted web app resolves packages and prepares immutable inputs. It has no Docker socket.
FROM worker AS cloud
ENV RIVETLINE_STUDIO_WORKER=false
USER $APP_UID
ENTRYPOINT ["dotnet", "ValenceWorks.Rivetline.Studio.dll"]
