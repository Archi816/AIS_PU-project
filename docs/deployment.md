# Configuration and deployment

## Local development

Requirements: Docker Compose. The local backend configuration is provided by `docker-compose.local.yml`; it uses Development mode, SQLite, and demo accounts.

```bash
cp backend/.env.example backend/.env
docker compose -f docker-compose.local.yml up --build
```

Open `http://localhost:5000`. Demo credentials are listed in the root [README](../README.md). Start the optional AI service separately:

```bash
cp ai-service/.env.example ai-service/.env
```

Fill in a model API key and a private `LEMS_SERVICE_API_KEY`, set the matching key in `backend/.env` as `AiService__ServiceKey`, then run:

```bash
docker compose -f ai-service/docker-compose.yml up --build
```

The image attempts to download the local embedding model during its build. After the service starts, initialize its demo equipment catalog:

```bash
docker compose -f ai-service/docker-compose.yml exec ai-service python -m app.catalog
```

Full retrieval also needs its document index populated (see [AI documentation](ai.md)). The AI compose file does not mount a persistent data volume, so its local SQLite catalog/index can be lost when the container is recreated.

## Shared deployment

The root `docker-compose.yml` includes all three service definitions. Create `backend/.env` and `ai-service/.env` from their examples and fill in secrets before starting the stack. The backend example expects SQL Server for Core and PostgreSQL for Ops; the AI example expects PostgreSQL in production. Configure provider credentials, TLS, database access rules, admin seed credentials, and the AI shared key using deployment secrets.

The frontend is the only public container port. It proxies `/api/*` to the backend. With `Security__BehindProxy=true`, the backend trusts forwarded address and protocol headers, so keep it private behind the configured proxy. Set `Security__RequireHttps=true` for HTTPS deployments.

Optional booking email uses SMTP. Set `Smtp__Host`, `Smtp__Port`, `Smtp__User`, `Smtp__Password`, `Smtp__From`, and `Smtp__PublicUrl` in the backend environment. Leaving the SMTP host empty disables email.

## Operations notes

- Set `Seed__AdminEmail` and a strong `Seed__AdminPassword` for first production admin creation. Demo accounts are seeded only in Development.
- Keep `.env` files, provider keys, database passwords, and the service key out of version control.
- Backend containers use `restart: unless-stopped`; configure health checks and monitoring in the hosting environment as needed. AI exposes `/health` and authenticated `/ready` endpoints.
- Back up both backend databases and the AI catalog/document index independently. See [database notes](databases.md) for schema and persistence behavior.
- The live project URL is linked from the root README. The repository does not define a deployment pipeline, cloud resource provisioning, or release procedure.
