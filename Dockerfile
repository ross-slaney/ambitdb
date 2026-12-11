# syntax=docker/dockerfile:1

FROM postgres:17-bookworm AS builder

RUN apt-get update && \
    apt-get install -y --no-install-recommends \
        build-essential \
        postgresql-server-dev-17 && \
    rm -rf /var/lib/apt/lists/*

WORKDIR /build/pg_ambit
COPY pg_ambit/Makefile pg_ambit/pg_ambit.control pg_ambit/pg_ambit--1.0.sql pg_ambit/pg_ambit--1.1.sql pg_ambit/pg_ambit--1.2.sql pg_ambit/pg_ambit--1.3.sql pg_ambit/pg_ambit--1.0--1.1.sql pg_ambit/pg_ambit--1.1--1.2.sql pg_ambit/pg_ambit--1.2--1.3.sql ./
COPY pg_ambit/src ./src

RUN make clean && make -j"$(nproc)" && make install

FROM postgres:17-bookworm

RUN apt-get update && \
    apt-get install -y --no-install-recommends \
        postgresql-17-pgvector && \
    rm -rf /var/lib/apt/lists/*

COPY --from=builder /usr/lib/postgresql/17/lib/pg_ambit.so /usr/lib/postgresql/17/lib/pg_ambit.so
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit.control /usr/share/postgresql/17/extension/pg_ambit.control
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit--1.0.sql /usr/share/postgresql/17/extension/pg_ambit--1.0.sql
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit--1.1.sql /usr/share/postgresql/17/extension/pg_ambit--1.1.sql
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit--1.2.sql /usr/share/postgresql/17/extension/pg_ambit--1.2.sql
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit--1.3.sql /usr/share/postgresql/17/extension/pg_ambit--1.3.sql
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit--1.0--1.1.sql /usr/share/postgresql/17/extension/pg_ambit--1.0--1.1.sql
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit--1.1--1.2.sql /usr/share/postgresql/17/extension/pg_ambit--1.1--1.2.sql
COPY --from=builder /usr/share/postgresql/17/extension/pg_ambit--1.2--1.3.sql /usr/share/postgresql/17/extension/pg_ambit--1.2--1.3.sql

# Ensure every initialized cluster preloads pg_ambit
RUN echo "shared_preload_libraries = 'pg_ambit'" >> /usr/share/postgresql/17/postgresql.conf.sample

# Provision ambit_template database on cluster init so CREATE DATABASE ... TEMPLATE ambit_template is <300ms
COPY docker/01-ambit-template.sh /docker-entrypoint-initdb.d/01-ambit-template.sh
RUN chmod +x /docker-entrypoint-initdb.d/01-ambit-template.sh
