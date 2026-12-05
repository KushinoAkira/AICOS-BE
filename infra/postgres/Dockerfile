# Railway / any host that cannot mount the init script as a volume.
# Build context: infra/postgres
#   docker build -t aicos/postgres infra/postgres
FROM pgvector/pgvector:pg16

COPY init/01-schemas-and-roles.sh /docker-entrypoint-initdb.d/01-schemas-and-roles.sh
RUN sed -i 's/\r$//' /docker-entrypoint-initdb.d/01-schemas-and-roles.sh \
    && chmod 755 /docker-entrypoint-initdb.d/01-schemas-and-roles.sh

# Official Postgres entrypoint drops privileges; declare non-root for image scanners (DS-0002).
USER postgres
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s --retries=5 \
  CMD pg_isready -U postgres || exit 1
