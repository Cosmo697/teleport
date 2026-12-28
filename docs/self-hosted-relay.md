# Self-Hosted Relay Guide

By default, Teleport uses **Iroh**'s public encrypted relay servers strictly as a fallback when two peers cannot establish a direct UDP QUIC connection (for example, both sides behind strict symmetric NATs or UDP-blocking corporate firewalls). All traffic is end-to-end encrypted via mutual TLS 1.3 using each peer's Ed25519 keypair—relays can never read filenames or file contents.

If you prefer complete infrastructure independence, you can deploy your own `iroh-relay` on any small Linux VPS with a domain name and TLS certificate.

## 1. Requirements
* A VPS with a public IPv4 (and optionally IPv6) address.
* A DNS `A` record pointing to the VPS (e.g., `relay.yourdomain.com`).
* Open firewall ports:
  * `TCP 443` (HTTPS / relay upgrade)
  * `TCP 80` (ACME TLS certificate renewal, if using Let's Encrypt)
  * `UDP 7842` (STUN / QAD NAT discovery, recommended)

## 2. Docker Compose Example

```yaml
services:
  iroh-relay:
    image: n0computer/iroh-relay:latest
    container_name: teleport-relay
    restart: unless-stopped
    ports:
      - "80:80"
      - "443:443"
      - "7842:7842/udp"
    volumes:
      - ./relay.toml:/etc/iroh-relay/relay.toml:ro
      - relay_certs:/var/lib/iroh-relay
    command: ["--config-path", "/etc/iroh-relay/relay.toml"]

volumes:
  relay_certs:
```

Example `relay.toml`:

```toml
enable_relay = true
enable_stun = true
enable_metrics = false

http_bind_addr = "[::]:80"

[tls]
cert_mode = "LetsEncrypt"
hostname = "relay.yourdomain.com"
contact = "admin@yourdomain.com"
prod_tls = true
cert_dir = "/var/lib/iroh-relay"
https_bind_addr = "[::]:443"
```

Start the relay:

```bash
docker compose up -d
```

## 3. Configure Teleport Clients

1. Open Teleport → **Settings (`⚙`)** → **Network**.
2. Enter your relay URL in **Custom Self-Hosted Relay URL**:
   ```
   https://relay.yourdomain.com
   ```
3. Ensure **Allow encrypted relay fallback** is checked and click **Save Settings**.
4. Restart Teleport so the new `RelayMap` binds cleanly to the endpoint.

Both peers should use the same custom relay URL (or include the relay hint in their invite ticket) for reliable rendezvous when direct UDP hole punching is unavailable.

## 4. Verifying Relay Reachability
* Check `https://relay.yourdomain.com/relay/probe` returns `200 OK`.
* Open Teleport's **Settings → Network → Export Diagnostics Bundle** and confirm `"has_relay": true`.
