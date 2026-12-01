# AI maintenance reports and demand forecasts

The AI service creates structured **preliminary** reports for repair requests and local synthetic-data demand forecasts. Reports do not diagnose equipment, control devices, or replace technician review.

## Request path

1. An authorized user requests analysis in the web app.
2. The backend sends the repair ticket, inventory number, and description to the AI service over HTTP with `X-Service-Key` authentication.
3. The AI service finds the matching equipment catalog record and retrieves relevant documentation context.
4. A configured model provider returns structured English lists: symptoms, possible causes, recommended checks, and missing information.
5. The backend stores the report or a safe error result with the repair request.

Provider credentials and the shared service key belong only on servers. Do not place them in frontend code. The backend has a 90-second AI request timeout; there is no automatic provider fallback or retry.

Demand forecasts follow a separate local inference path: the authenticated backend
resolves equipment IDs, maps inventory prefixes to trained equipment types, and
sends the request to the Python Random Forest endpoint. Forecasting does not call
OpenRouter or Azure OpenAI. The model predicts aggregate type/day demand; rows for
multiple devices of the same type repeat that aggregate estimate and are not
independent per-device predictions.

## Retrieval modes

`RETRIEVAL_MODE=summary` searches the reviewed summary text associated with catalog items. `RETRIEVAL_MODE=full` searches separately indexed passages from sources listed in `ai-service/data/full_sources.json`. Full mode embeds source passages using the local `BAAI/bge-small-en-v1.5` model, ranks passages by semantic similarity with a small lexical boost, and selects up to four relevant passages. The model must cite supplied passage IDs; the service returns only cited sources.

Starting the API does not initialize the SQLite equipment catalog or index documents. For local development, start the service and run `docker compose -f ai-service/docker-compose.yml exec ai-service python -m app.catalog` to load demo equipment. The full-source index is built explicitly by `ai-service/app/index_documents.py`; it requires the configured database and source manifest. The source catalog and demo equipment are project data, not a verified institutional inventory. Some sources are selected topics or general manufacturer guidance, not complete service manuals. Extracted PDF text has no OCR fallback.

## Configuration

Start with `ai-service/.env.example`. Set `LEMS_SERVICE_API_KEY` to a private random value of at least 32 characters and set the same value as `AiService__ServiceKey` in the backend configuration. Configure a model provider (`openrouter` or `azure`) and its key. The example selects OpenRouter and full retrieval; provider/model availability and quota depend on that provider.

For shared deployment, configure `DATABASE_URL` for PostgreSQL with verified TLS and CA trust as described in the AI service configuration. `GET /health` checks only process liveness. Authenticated `GET /ready` checks the catalog, local embedding model, and provider configuration, but does not make a live model request or confirm quota.

The API contract, request limits, response fields, and error codes are documented in [`ai-service/API_CONTRACT.md`](../ai-service/API_CONTRACT.md). For indexing details, see [`ai-service/app/index_documents.py`](../ai-service/app/index_documents.py) and [`ai-service/data/full_sources.json`](../ai-service/data/full_sources.json).

## Limitations

- Reports are generated in English and are sensitive to the quality and language of the repair description.
- Documentation references indicate retrieved context; they do not validate every generated hypothesis.
- An unavailable documentation status may mean no relevant cited passages were found; it does not by itself prove the database is broken.
- AI service failures are returned to the application and do not block the repair workflow. Review generated advice before acting on it.
