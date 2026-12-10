# syntax=docker/dockerfile:1

# ---- Build stage ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/PTL.Lambda.RemoveCustomerData/PTL.Lambda.RemoveCustomerData.csproj", "src/PTL.Lambda.RemoveCustomerData/"]
COPY ["src/PTL.Lambda.Shared/PTL.Lambda.Shared.csproj", "src/PTL.Lambda.Shared/"]

RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore "src/PTL.Lambda.RemoveCustomerData/PTL.Lambda.RemoveCustomerData.csproj" \
    -r linux-x64 -p:SelfContained=true -p:PublishReadyToRun=true

COPY . .
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish "src/PTL.Lambda.RemoveCustomerData/PTL.Lambda.RemoveCustomerData.csproj" -c Release -o /app/publish \
    --no-restore -r linux-x64 --self-contained true -p:PublishReadyToRun=true

# ---- Runtime stage: AWS Lambda custom runtime (Amazon Linux 2023) ----
# Lambda only supports Linux containers - unrelated to the ECS apps' Windows
# base images (apha-ptl-apps), and must not be changed to a Windows image.
FROM public.ecr.aws/lambda/provided:al2023 AS final
WORKDIR /var/task

# Microsoft.Data.SqlClient requires ICU and throws NotSupportedException under
# InvariantGlobalization - al2023's minimal image has no ICU package by default.
# tzdata provides Europe/London for UkClock (UK-local reference date and audit timestamps).
# The base image lags behind the Amazon Linux security repository, and al2023 pins dnf to the
# release the image was built from, so --releasever=latest is needed to pick up fixed packages.
# The image's dnf is microdnf, which has no --security option, so everything is upgraded.
RUN dnf upgrade -y --releasever=latest \
    && dnf install -y --releasever=latest libicu tzdata \
    && dnf clean all

COPY --from=build /app/publish .

ENTRYPOINT ["./PTL.Lambda.RemoveCustomerData"]
