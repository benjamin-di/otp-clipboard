FROM python:3.12-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    OTP_RELAY_STATE_DIR=/data \
    OTP_RELAY_HOST=0.0.0.0 \
    OTP_RELAY_PORT=8080

RUN groupadd --system --gid 10001 relay \
    && useradd --system --uid 10001 --gid 10001 --no-create-home --shell /usr/sbin/nologin relay \
    && mkdir -p /app /data \
    && chown 10001:10001 /data \
    && chmod 0700 /data

WORKDIR /app

COPY requirements.in /app/requirements.in
RUN pip install --no-cache-dir -r /app/requirements.in

COPY app.py /app/app.py

USER 10001:10001
VOLUME ["/data"]
EXPOSE 8080

CMD ["python", "app.py"]
