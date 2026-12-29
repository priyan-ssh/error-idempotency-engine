import type { DomainItem } from "./client.js";

/**
 * Used only when the engine cannot be reached at startup.
 * Must match migrations/006_seed_broad_domains.sql; a test checks the keys.
 */
export const FALLBACK_DOMAINS: Array<Pick<DomainItem, "name" | "description">> = [
  { name: "app", description: "Raised by application code or its runtime: exceptions, null references, bad configuration" },
  { name: "build", description: "Raised by tooling: compilers, package managers, containers, CI" },
  { name: "database", description: "Raised by a database server or client: Postgres, MySQL, Redis, connection pools, migrations" },
  { name: "default", description: "None of the other domains fit, or you are unsure" },
  { name: "network", description: "Raised by connectivity: DNS, TLS, timeouts, proxies, ports, firewalls, raw socket errors" },
  { name: "os", description: "Raised by the operating system: permissions, disk, memory, processes, systemd, drivers, WSL" },
];

export const DOMAIN_TIE_BREAK =
  "Pick the component that raised the error, not the one affected (an Npgsql error logged by a .NET app is 'database'; a raw ECONNREFUSED from a socket call is 'network'). Put specifics such as service or version in context, not in the domain. If still unsure, use 'default'.";

export function domainSignature(domains: DomainChoice[]): string {
  return JSON.stringify(domains.map((d) => [d.name, d.description ?? ""]));
}

export type DomainChoice = Pick<DomainItem, "name" | "description">;

export function describeDomains(domains: DomainChoice[]): string {
  const lines = domains.map((d) => `- ${d.name}: ${d.description ?? "(no description)"}`);
  return `Domain, one of:\n${lines.join("\n")}\n${DOMAIN_TIE_BREAK}`;
}

export function domainKeys(domains: DomainChoice[]): [string, ...string[]] {
  const keys = domains.map((d) => d.name);
  if (keys.length === 0) {
    throw new Error("The engine returned no domains.");
  }
  return keys as [string, ...string[]];
}
