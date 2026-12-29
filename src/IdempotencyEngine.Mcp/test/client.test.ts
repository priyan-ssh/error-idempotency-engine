import { describe, expect, it, vi } from "vitest";
import { EngineClient } from "../src/client.js";
import {
  handleListDomains,
  handleLookupError,
  handleRecordProblem,
  handleRecordSolution,
} from "../src/server.js";

function jsonResponse(body: unknown, status = 200, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "content-type": "application/json", ...headers },
  });
}

describe("IdempotencyEngine MCP client & tool handlers", () => {
  it("lookup_error posts to /lookup and returns §12 shape plus solution_id", async () => {
    const fetchMock = vi.fn(async () =>
      jsonResponse({
        found: true,
        anchor_id: "11111111-1111-1111-1111-111111111111",
        variant_id: "22222222-2222-2222-2222-222222222222",
        solution_id: "33333333-3333-3333-3333-333333333333",
        solution: "systemctl start postgresql",
        distance: null,
        verified: true,
      })
    );

    const client = new EngineClient("http://127.0.0.1:5080", fetchMock as unknown as typeof fetch);
    const res = await handleLookupError(client, {
      text: "connection refused",
      kind: "error",
      domain: "postgres",
      context: { host: "db-01", port: 5432 },
    });

    expect(res.isError).toBeUndefined();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe("http://127.0.0.1:5080/lookup");
    expect(init.method).toBe("POST");
    expect(JSON.parse(init.body as string)).toEqual({
      kind: "error",
      domain: "postgres",
      text: "connection refused",
      context: { host: "db-01", port: 5432 },
    });

    const parsed = JSON.parse(res.content[0].text);
    expect(parsed.solution_id).toBe("33333333-3333-3333-3333-333333333333");
    expect(parsed.solution).toBe("systemctl start postgresql");
  });

  it("record_problem posts to /ingest/sync with origin=agent and UUID event_id", async () => {
    const fetchMock = vi.fn(async () =>
      jsonResponse({
        success: true,
        incident_id: "11111111-1111-1111-1111-111111111111",
        processed_count: 1,
        samples: [
          {
            event_id: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            anchor_id: "11111111-1111-1111-1111-111111111111",
            variant_id: "22222222-2222-2222-2222-222222222222",
            outcome: "new",
          },
        ],
      })
    );

    const client = new EngineClient("http://127.0.0.1:5080", fetchMock as unknown as typeof fetch);
    const res = await handleRecordProblem(client, {
      text: "hibernation fails on wake",
      domain: "hibernation",
      context: { kernel: "6.8" },
    });

    expect(res.isError).toBeUndefined();
    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe("http://127.0.0.1:5080/ingest/sync");
    const sent = JSON.parse(init.body as string);
    expect(sent.kind).toBe("error");
    expect(sent.origin).toBe("agent");
    expect(sent.samples[0].event_id).toMatch(
      /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
    );

    const parsed = JSON.parse(res.content[0].text);
    expect(parsed.variant_id).toBe("22222222-2222-2222-2222-222222222222");
    expect(parsed.outcome).toBe("new");
  });

  it("record_solution returns 201 solution_id and treats 409 as look-up-and-retry (not isError)", async () => {
    const variantId = "22222222-2222-2222-2222-222222222222";
    const okFetch = vi.fn(async () => jsonResponse({ solution_id: "44444444-4444-4444-4444-444444444444" }, 201));
    const okClient = new EngineClient("http://127.0.0.1:5080", okFetch as unknown as typeof fetch);
    const okRes = await handleRecordSolution(okClient, {
      variant_id: variantId,
      text: "enable systemd service",
      expected_solution_id: null,
    });
    expect(okRes.isError).toBe(false);
    expect(JSON.parse(okRes.content[0].text)).toEqual({
      recorded: true,
      solution_id: "44444444-4444-4444-4444-444444444444",
    });

    const conflictFetch = vi.fn(async () =>
      jsonResponse(
        {
          title: "Conflict",
          status: 409,
          detail: "Expected solution is stale.",
          current_solution_id: "55555555-5555-5555-5555-555555555555",
        },
        409
      )
    );
    const conflictClient = new EngineClient("http://127.0.0.1:5080", conflictFetch as unknown as typeof fetch);
    const conflictRes = await handleRecordSolution(conflictClient, {
      variant_id: variantId,
      text: "competing fix",
      expected_solution_id: "33333333-3333-3333-3333-333333333333",
    });

    expect(conflictRes.isError).toBe(false);
    const parsed = JSON.parse(conflictRes.content[0].text);
    expect(parsed.conflict).toBe(true);
    expect(parsed.current_solution_id).toBe("55555555-5555-5555-5555-555555555555");
    expect(parsed.message).toContain("lookup_error");
  });

  it("translates 422 ProblemDetails and 503 Retry-After into clear MCP errors", async () => {
    const fetch422 = vi.fn(async () =>
      jsonResponse(
        {
          title: "Unknown domain",
          status: 422,
          detail: "Unknown domain 'bogus'.",
          valid_domains: ["default", "postgres"],
        },
        422
      )
    );
    const res422 = await handleLookupError(
      new EngineClient("http://127.0.0.1:5080", fetch422 as unknown as typeof fetch),
      { text: "err", domain: "bogus" }
    );
    expect(res422.isError).toBe(true);
    expect(res422.content[0].text).toContain("422");
    expect(res422.content[0].text).toContain("default, postgres");

    const fetch503 = vi.fn(async () =>
      jsonResponse(
        {
          title: "Service Unavailable",
          status: 503,
          detail: "The service is temporarily busy.",
        },
        503,
        { "retry-after": "1" }
      )
    );
    const res503 = await handleRecordProblem(
      new EngineClient("http://127.0.0.1:5080", fetch503 as unknown as typeof fetch),
      { text: "err" }
    );
    expect(res503.isError).toBe(true);
    expect(res503.content[0].text).toContain("503");
    expect(res503.content[0].text).toContain("Retry after 1s");
  });

  it("reports the per-sample failure reason when an ingest returns 503 with sample results", async () => {
    const fetchBusy = vi.fn(async () =>
      jsonResponse(
        {
          success: false,
          stored_count: 0,
          failed_count: 1,
          samples: [{ event_id: "e1", anchor_id: null, variant_id: null, outcome: "failed", retryable: true, reason: "lock_timeout" }],
        },
        503,
        { "retry-after": "1" }
      )
    );
    const res = await handleRecordProblem(
      new EngineClient("http://127.0.0.1:5080", fetchBusy as unknown as typeof fetch),
      { text: "err" }
    );
    expect(res.isError).toBe(true);
    expect(res.content[0].text).toContain("lock_timeout");
    expect(res.content[0].text).toContain("safe to retry");
    expect(res.content[0].text).toContain("Retry after 1s");
  });

  it("list_domains fetches GET /domains", async () => {
    const fetchDomains = vi.fn(async () =>
      jsonResponse([{ name: "default", description: "Default", shape_version: "v1", created_at: "2026-01-01T00:00:00Z" }])
    );
    const res = await handleListDomains(
      new EngineClient("http://127.0.0.1:5080", fetchDomains as unknown as typeof fetch)
    );
    expect(res.isError).toBeUndefined();
    const list = JSON.parse(res.content[0].text);
    expect(list).toHaveLength(1);
    expect(list[0].name).toBe("default");
  });
});

describe("domain choices", () => {
  it("fallback keys match the domains seeded by migration 006", async () => {
    const { readFileSync } = await import("node:fs");
    const { FALLBACK_DOMAINS } = await import("../src/domains.js");
    const sql = readFileSync(new URL("../../../migrations/006_seed_broad_domains.sql", import.meta.url), "utf8");
    const seeded = [...sql.matchAll(/^\s*\('(\w+)',/gm)].map((m) => m[1]);
    expect(seeded.length).toBeGreaterThan(0);
    expect(FALLBACK_DOMAINS.map((d) => d.name).sort()).toEqual([...seeded, "default"].sort());
  });

  it("tool schemas offer exactly the given domains and describe the tie-break", async () => {
    const { InMemoryTransport } = await import("@modelcontextprotocol/sdk/inMemory.js");
    const { Client } = await import("@modelcontextprotocol/sdk/client/index.js");
    const { createMcpServer } = await import("../src/server.js");
    const domains = [
      { name: "database", description: "db things" },
      { name: "default", description: "unsure" },
    ];
    const server = createMcpServer(new EngineClient("http://127.0.0.1:1"), domains);
    const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
    const mcp = new Client({ name: "test", version: "0" });
    await Promise.all([server.connect(serverSide), mcp.connect(clientSide)]);

    const { tools } = await mcp.listTools();
    for (const name of ["lookup_error", "record_problem"]) {
      const schema = tools.find((t) => t.name === name)!.inputSchema as {
        properties: { domain: { enum: string[]; description: string } };
      };
      expect(schema.properties.domain.enum).toEqual(["database", "default"]);
      expect(schema.properties.domain.description).toContain("component that raised the error");
    }
    await mcp.close();
  });

  it("record_problem and lookup_error default to the same kind, so a recorded problem is found again", async () => {
    const { InMemoryTransport } = await import("@modelcontextprotocol/sdk/inMemory.js");
    const { Client } = await import("@modelcontextprotocol/sdk/client/index.js");
    const { createMcpServer } = await import("../src/server.js");
    const server = createMcpServer(new EngineClient("http://127.0.0.1:1"), [{ name: "default", description: "x" }]);
    const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
    const mcp = new Client({ name: "test", version: "0" });
    await Promise.all([server.connect(serverSide), mcp.connect(clientSide)]);

    const { tools } = await mcp.listTools();
    const kindDefault = (name: string) =>
      (tools.find((t) => t.name === name)!.inputSchema as { properties: { kind: { default: string } } }).properties.kind.default;
    expect(kindDefault("record_problem")).toBe("error");
    expect(kindDefault("lookup_error")).toBe(kindDefault("record_problem"));
    await mcp.close();
  });

  it("setDomains changes the offered keys without a restart, and omits the default when 'default' is gone", async () => {
    const { InMemoryTransport } = await import("@modelcontextprotocol/sdk/inMemory.js");
    const { Client } = await import("@modelcontextprotocol/sdk/client/index.js");
    const { createManagedMcpServer } = await import("../src/server.js");
    const managed = createManagedMcpServer(new EngineClient("http://127.0.0.1:1"), [{ name: "default", description: "x" }]);
    const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
    const mcp = new Client({ name: "test", version: "0" });
    await Promise.all([managed.server.connect(serverSide), mcp.connect(clientSide)]);

    type DomainSchema = { properties: { domain: { enum: string[]; default?: string } }; required?: string[] };
    const domainSchema = async () =>
      (await mcp.listTools()).tools.find((t) => t.name === "lookup_error")!.inputSchema as unknown as DomainSchema;

    expect((await domainSchema()).properties.domain.enum).toEqual(["default"]);
    managed.setDomains([{ name: "database", description: "db" }, { name: "os", description: "os" }]);
    const updated = await domainSchema();
    expect(updated.properties.domain.enum).toEqual(["database", "os"]);
    expect(updated.required).toContain("domain");
    await mcp.close();
  });
});
