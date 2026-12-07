FROM python:3.13-slim
LABEL org.opencontainers.image.title="Svichka companion" \
      org.opencontainers.image.version="4.1.0" \
      org.opencontainers.image.authors="korsyn.<div>" \
      org.opencontainers.image.licenses="MIT"
ENV PYTHONUNBUFFERED=1 PYTHONDONTWRITEBYTECODE=1
WORKDIR /app
RUN groupadd --gid 10001 svichka && useradd --uid 10001 --gid 10001 --no-create-home svichka && \
    install -d -o svichka -g svichka -m 0700 /data
COPY catalog.json service.py ./
USER 10001:10001
EXPOSE 8080
CMD ["python", "service.py", "serve"]
