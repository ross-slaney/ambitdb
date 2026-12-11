MODULE_big = pg_ambit
OBJS = \
	src/pg_ambit.o \
	src/ambit_principal.o \
	src/ambit_intervals.o \
	src/ambit_policy.o \
	src/ambit_gist.o \
	src/ambit_planner.o

EXTENSION = pg_ambit
DATA = pg_ambit--1.0.sql pg_ambit--1.1.sql pg_ambit--1.2.sql pg_ambit--1.3.sql pg_ambit--1.0--1.1.sql pg_ambit--1.1--1.2.sql pg_ambit--1.2--1.3.sql
PGFILEDESC = "pg_ambit - Native PostgreSQL hierarchical authorization and subtree-aware GiST index"

PG_CFLAGS = -std=c11 -Wall -Wextra -Wno-unused-parameter -Wno-clobbered -Wno-sign-compare

PG_CONFIG ?= pg_config
PGXS := $(shell $(PG_CONFIG) --pgxs)
include $(PGXS)
