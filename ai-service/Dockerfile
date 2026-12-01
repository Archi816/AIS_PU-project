FROM python:3.13-slim
WORKDIR /srv
ENV PYTHONUNBUFFERED=1 PIP_NO_CACHE_DIR=1 HF_HOME=/srv/.cache
ENV DEMAND_RF_MODEL_PATH=/srv/models/best_random_forest.pkl DEMAND_CONFIG_PATH=/srv/demand-data/config.json
COPY ai-service/requirements.txt ./
RUN pip install -r requirements.txt
COPY ai-service/app ./app
COPY ai-service/data ./data
COPY demand-data/models/best_random_forest.pkl ./models/best_random_forest.pkl
COPY demand-data/config.json ./demand-data/config.json
# one-time download of the local search model (baked into the image)
RUN python -m app.retrieval || echo "model download skipped (do it at first run)"
EXPOSE 8000
CMD ["uvicorn", "app.main:app", "--host", "0.0.0.0", "--port", "8000"]
