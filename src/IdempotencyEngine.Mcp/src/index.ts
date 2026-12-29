#!/usr/bin/env node
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { EngineClient } from "./client.js";
import { FALLBACK_DOMAINS, domainSignature } from "./domains.js";
import { createManagedMcpServer } from "./server.js";

const REFRESH_MS = 60_000;

async function main(): Promise<void> {
  const client = new EngineClient(process.env.ENGINE_URL);
  let domains: Array<{ name: string; description: string | null }> = FALLBACK_DOMAINS;
  try {
    domains = await client.listDomains();
  } catch (err) {
    console.error(
      `Could not read domains from the engine (${err instanceof Error ? err.message : String(err)}); using the built-in list and retrying every ${REFRESH_MS / 1000}s.`
    );
  }

  const { server, setDomains } = createManagedMcpServer(client, domains);
  let current = domainSignature(domains);

  // Pick up domains added later, and recover when the engine starts after this server.
  setInterval(async () => {
    try {
      const latest = await client.listDomains();
      const signature = domainSignature(latest);
      if (signature !== current) {
        current = signature;
        setDomains(latest);
        console.error(`Domain list updated: ${latest.map((d) => d.name).join(", ")}`);
      }
    } catch {
      // Engine unreachable: keep the current list and try again on the next tick.
    }
  }, REFRESH_MS).unref();

  const transport = new StdioServerTransport();
  await server.connect(transport);
}

main().catch((err) => {
  console.error("Fatal MCP server error:", err);
  process.exit(1);
});
