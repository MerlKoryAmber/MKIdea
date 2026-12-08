FROM python:3.12-slim

WORKDIR /opt/netstub

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY netstub ./netstub

RUN mkdir -p /var/lib/netstub \
    && useradd --system --home /var/lib/netstub --shell /usr/sbin/nologin netstub \
    && chown -R netstub:netstub /var/lib/netstub

USER netstub
ENV NETSTUB_HOST_KEY=/var/lib/netstub/ssh_host_key
ENV PYTHONUNBUFFERED=1

# Порт задаётся при запуске; типичные: 2201 cisco, 2202 f5, 2203 checkpoint
EXPOSE 2201 2202 2203

ENTRYPOINT ["python", "-m", "netstub"]
CMD ["--mode", "cisco", "--port", "2201"]
