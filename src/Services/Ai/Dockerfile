# Build from the Ai folder:  docker build -t aicos/ai src/Services/Ai
FROM python:3.11-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1

WORKDIR /srv

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY app ./app

RUN useradd --system --uid 10001 aicos
USER aicos

EXPOSE 8000
# Railway injects PORT (often 8080); exec-form CMD does not expand env vars.
CMD ["sh", "-c", "uvicorn app.main:app --host 0.0.0.0 --port ${PORT:-8000}"]
