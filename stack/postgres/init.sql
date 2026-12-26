-- One PostgreSQL for the whole hosted stack (stack/compose.saas.yaml): a
-- database and an owner per service, as each environment's Cloud SQL has.
-- Runs once, when the volume is created. Development passwords only.
CREATE ROLE keycloak LOGIN PASSWORD 'keycloak';
CREATE DATABASE keycloak OWNER keycloak;

CREATE ROLE accounts LOGIN PASSWORD 'accounts';
CREATE DATABASE accounts OWNER accounts;

CREATE ROLE arxtic LOGIN PASSWORD 'arxtic';
CREATE DATABASE arxtic OWNER arxtic;

CREATE ROLE biostox LOGIN PASSWORD 'biostox';
CREATE DATABASE biostox OWNER biostox;

CREATE ROLE caxadia LOGIN PASSWORD 'caxadia';
CREATE DATABASE caxadia OWNER caxadia;

CREATE ROLE chaox LOGIN PASSWORD 'chaox';
CREATE DATABASE chaox OWNER chaox;

CREATE ROLE ayrport LOGIN PASSWORD 'ayrport';
CREATE DATABASE ayrport OWNER ayrport;

CREATE ROLE xygnal LOGIN PASSWORD 'xygnal';
CREATE DATABASE xygnal OWNER xygnal;
