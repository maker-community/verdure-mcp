# Verdure MCP on K3s

This chart runs one replica behind Traefik. Set node to the Kubernetes hostname that owns the dedicated local directory. Verify that the data disk is mounted before creating keys-v12, audios, generated-images and generated-audio under the configured path. Local volume capacity is descriptive and does not enforce a filesystem quota.

Provision mcp-tls with a valid TLS certificate and mcp-runtime-v12 with the server-only appsettings.json. Use an independent database and a limited role with schema creation rights. Never reuse the previous runtime secret or Helm revision 1 for rollback. A fresh database has no service catalog, tokens or device bindings. The previous image task history and media remain separate.

Use helm upgrade --install verdure-mcp deploy/mcp -n verdure-mcp --set node=HOSTNAME. Verify /health, the Keycloak redirect, /dashboard, anonymous API rejection and Hangfire heartbeat. The runtime Secret is mounted with subPath, so changes require a rollout restart. Renew the namespace TLS secret when the wildcard certificate rotates. Preserve the PVC and key directory on upgrades. Ensure the image is imported on the selected node if the registry is unavailable.

## OpenAI-compatible image generation

Set imageApi.secretName to an existing Secret in the release namespace with an apiKey entry. Leave this value empty to keep the existing provider. Configure imageApi.baseUrl with the API prefix ending in /v1 and imageApi.model with the exact model ID returned by GET /v1/models for the account. The server appends /images/generations. Rotate the Secret and restart the Deployment to load changes.

The default model is gpt-image-2.6. A request generates one PNG. Landscape and portrait requests map to 1536x1024 and 1024x1536. After successful local storage, use ImageUrl to retrieve the result. The task keeps the Base64 only as a fallback if storage fails. A provider returning only an HTTPS link bypasses file storage and attachment delivery. Enabling a catalog item changes visibility only. Keep MCP authentication enabled and review usage limits before activating a paid account.
