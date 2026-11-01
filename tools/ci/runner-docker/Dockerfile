FROM ghcr.io/actions/actions-runner:latest

USER root

ARG WORKER_UID=997
ARG WORKER_GID=985

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        bash build-essential ca-certificates curl gh git gzip \
        libssl-dev musl-tools openssh-client \
        pkg-config procps python3 tar unzip util-linux zlib1g \
    && rm -rf /var/lib/apt/lists/* \
    && test "${WORKER_UID}" -ne 0 \
    && groupadd --gid "${WORKER_GID}" v8-ci-worker \
    && if getent passwd "${WORKER_UID}" >/dev/null; then \
        usermod --login v8-ci-worker --gid "${WORKER_GID}" --groups '' \
            --home /var/lib/v8-ci-worker --shell /bin/bash \
            "$(getent passwd "${WORKER_UID}" | cut -d: -f1)"; \
    else \
        useradd --uid "${WORKER_UID}" --gid "${WORKER_GID}" \
            --home-dir /var/lib/v8-ci-worker --no-create-home --shell /bin/bash v8-ci-worker; \
    fi

ENV HOME=/var/lib/v8-ci-worker \
    PATH=/var/lib/v8-ci-worker/.cargo/bin:/usr/local/bin:/usr/bin:/bin \
    LANG=C.UTF-8 \
    PYTHONDONTWRITEBYTECODE=1

COPY start-runner.sh /opt/start-runner.sh

USER ${WORKER_UID}:${WORKER_GID}
WORKDIR /var/lib/v8-ci-worker/runner
CMD ["/bin/bash", "/opt/start-runner.sh"]
