import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { z } from "zod";
import { ApiError, EngineClient } from "./client.js";
import { DomainChoice, describeDomains, domainKeys } from "./domains.js";

export type ToolResponse = {
  content: Array<{ type: "text"; text: string }>;
  isError?: boolean;
};

export function formatToolError(err: unknown): ToolResponse {
  if (err instanceof ApiError) {
    return {
      content: [{ type: "text", text: `API error ${err.status}: ${err.message}` }],
      isError: true,
    };
  }

  const msg = err instanceof Error ? err.message : String(err);
  return {
    content: [{ type: "text", text: `Request failed: ${msg}` }],
    isError: true,
  };
}

export async function handleLookupError(
  client: EngineClient,
  args: {
    text: string;
    kind?: "error" | "problem" | "decision";
    domain?: string;
    context?: Record<string, unknown>;
  }
): Promise<ToolResponse> {
  try {
    const result = await client.lookupError(args);
    return {
      content: [{ type: "text", text: JSON.stringify(result) }],
    };
  } catch (err) {
    return formatToolError(err);
  }
}

export async function handleRecordProblem(
  client: EngineClient,
  args: {
    text: string;
    domain?: string;
    kind?: "error" | "problem" | "decision";
    context?: Record<string, unknown>;
  }
): Promise<ToolResponse> {
  try {
    // Defaults to the same kind lookup_error uses, so what an agent records is what it finds again.
    const result = await client.recordProblem({ ...args, kind: args.kind ?? "error" });
    return {
      content: [{ type: "text", text: JSON.stringify(result) }],
    };
  } catch (err) {
    return formatToolError(err);
  }
}

export async function handleRecordSolution(
  client: EngineClient,
  args: {
    variant_id: string;
    text: string;
    expected_solution_id?: string | null;
  }
): Promise<ToolResponse> {
  try {
    const result = await client.recordSolution(args);
    return {
      content: [{ type: "text", text: JSON.stringify(result) }],
      isError: false,
    };
  } catch (err) {
    return formatToolError(err);
  }
}

export async function handleListDomains(client: EngineClient): Promise<ToolResponse> {
  try {
    const domains = await client.listDomains();
    return {
      content: [{ type: "text", text: JSON.stringify(domains) }],
    };
  } catch (err) {
    return formatToolError(err);
  }
}

const KIND = z.enum(["error", "problem", "decision"]);

function domainField(domains: DomainChoice[]) {
  const keys = domainKeys(domains);
  const field = z.enum(keys).describe(describeDomains(domains));
  // Only default to "default" when the engine actually offers it; otherwise the agent must choose.
  return keys.includes("default") ? field.optional().default("default") : field;
}

function lookupShape(domains: DomainChoice[]) {
  return {
    text: z.string().min(1).describe("The error line, problem statement, or decision text"),
    kind: KIND.optional().default("error"),
    domain: domainField(domains),
    context: z.record(z.string(), z.unknown()).optional().describe("Structured context key-values"),
  };
}

function recordShape(domains: DomainChoice[]) {
  return {
    text: z.string().min(1).describe("The problem description or error text"),
    kind: KIND.optional().default("error").describe("Keep the default so lookup_error finds it again"),
    domain: domainField(domains),
    context: z.record(z.string(), z.unknown()).optional().describe("Structured context key-values"),
  };
}

export interface ManagedMcpServer {
  server: McpServer;
  /** Replaces the domain choices offered by the tools and tells clients the tool list changed. */
  setDomains(domains: DomainChoice[]): void;
}

export function createMcpServer(client: EngineClient, domains: DomainChoice[]): McpServer {
  return createManagedMcpServer(client, domains).server;
}

export function createManagedMcpServer(client: EngineClient, domains: DomainChoice[]): ManagedMcpServer {
  const server = new McpServer({
    name: "idempotency-engine",
    version: "1.0.0",
  });

  const lookupTool = server.tool(
    "lookup_error",
    "Look up known solutions for an error, problem, or decision across exact, variant KNN, and anchor ANN tiers. distance=null means an exact match; a number means the solution belongs to a similar but different context or error, so check it applies before using it.",
    lookupShape(domains),
    async (args) => handleLookupError(client, args)
  );

  const recordTool = server.tool(
    "record_problem",
    "Record an error, problem or decision occurrence via /ingest/sync (origin=agent) and return its variant_id and outcome. kind defaults to 'error', the same default lookup_error uses.",
    recordShape(domains),
    async (args) => handleRecordProblem(client, args)
  );

  server.tool(
    "record_solution",
    "Record or supersede a solution on a variant using optimistic concurrency (expected_solution_id).",
    {
      variant_id: z.string().uuid().describe("Target variant UUID"),
      text: z.string().min(1).describe("Solution text (markdown)"),
      expected_solution_id: z
        .string()
        .uuid()
        .nullable()
        .optional()
        .describe("UUID of the current solution being superseded, or null if none"),
    },
    async (args) => handleRecordSolution(client, args)
  );

  server.tool(
    "list_domains",
    "List all registered domains in the Idempotency Engine.",
    {},
    async () => handleListDomains(client)
  );

  return {
    server,
    setDomains(next: DomainChoice[]) {
      lookupTool.update({ paramsSchema: lookupShape(next) } as never);
      recordTool.update({ paramsSchema: recordShape(next) } as never);
      server.sendToolListChanged();
    },
  };
}
