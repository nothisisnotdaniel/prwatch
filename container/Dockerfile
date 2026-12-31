# The page as a Linux arm64 container (docs/container.md). .github/scripts/build-container.sh builds it from the finished
# publish output, which is the whole build context: nothing runs, and no secret is needed, while the image is built.
# Dependabot updates the one FROM line (.github/dependabot.yml); its digest is what counts.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
# .NET's diagnostics open a socket in /tmp, which a read-only container doesn't have.
ENV DOTNET_EnableDiagnostics=0
COPY . /app
# The base image's own "app" user. The files stay root's, so the program can't change itself.
USER 1654:1654
# The caller appends --TailnetHost <host>; without it the page refuses to start (exit code 2).
ENTRYPOINT ["/app/PRWatch", "--RemoteWorkers", "true", "--TokenFile", "/data/access-token"]
