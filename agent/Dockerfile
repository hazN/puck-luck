# The chat server. It only needs requests and python-dotenv, not the analysis packages
# in the root requirements.txt, so the image stays small for a 1 GB server.
FROM python:3.13-slim
WORKDIR /app

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

# --chmod because COPY keeps the host's permissions: files private to the server's login user
# would be unreadable to the agent user below, and the container would crash on start.
COPY --chmod=644 *.py chat.html ./

# Listen on every interface inside the container; compose publishes no port for it, so only
# Caddy can reach it. The usage counter lives on a volume so it survives rebuilds.
ENV AGENT_HOST=0.0.0.0 \
    AGENT_USAGE_FILE=/data/usage.json \
    PYTHONUNBUFFERED=1

# Run as a normal user, not root. /data is created here so the volume starts out owned by it.
RUN useradd --create-home agent && mkdir /data && chown agent /data
USER agent

EXPOSE 8090
CMD ["python", "server.py"]
