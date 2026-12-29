import { randomUUID } from "node:crypto";

export interface ProblemDetails {
  title?: string;
  status?: number;
  detail?: string;
  valid_domains?: string[];
  errors?: string[] | Record<string, string[]>;
  current_solution_id?: string | null;
  traceId?: string;
  /** Ingest failures (503/500) return per-sample results instead of ProblemDetails. */
  samples?: Array<{ outcome?: string; retryable?: boolean; reason?: string }>;
}

export interface LookupResult {
  found: boolean;
  anchor_id: string | null;
  variant_id: string | null;
  solution_id: string | null;
  solution: string | null;
  distance: number | null;
  verified: boolean;
}

export interface RecordProblemResult {
  anchor_id: string | null;
  variant_id: string | null;
  outcome: string | null;
  event_id: string;
}

export interface RecordSolutionSuccess {
  recorded: true;
  solution_id: string;
}

export interface RecordSolutionConflict {
  conflict: true;
  current_solution_id: string | null;
  message: string;
}

export type RecordSolutionResult = RecordSolutionSuccess | RecordSolutionConflict;

export interface DomainItem {
  name: string;
  description: string | null;
  shape_version: string;
  created_at: string;
}

export class ApiError extends Error {
  constructor(
    public readonly status: number,
    message: string,
    public readonly retryAfter?: string | null,
    public readonly problem?: ProblemDetails | null
  ) {
    super(message);
    this.name = "ApiError";
  }
}

export type FetchLike = typeof fetch;

export class EngineClient {
  private readonly baseUrl: string;
  private readonly fetchFn: FetchLike;

  constructor(baseUrl?: string, fetchFn?: FetchLike) {
    this.baseUrl = (baseUrl ?? process.env.ENGINE_URL ?? "http://127.0.0.1:5080").replace(/\/+$/, "");
    this.fetchFn = fetchFn ?? fetch;
  }

  async lookupError(params: {
    text: string;
    kind?: "error" | "problem" | "decision";
    domain?: string;
    context?: Record<string, unknown>;
  }): Promise<LookupResult> {
    return this.requestJson<LookupResult>("/lookup", {
      method: "POST",
      body: JSON.stringify({
        kind: params.kind ?? "error",
        domain: params.domain ?? "default",
        text: params.text,
        context: params.context ?? null,
      }),
    });
  }

  async recordProblem(params: {
    text: string;
    domain?: string;
    context?: Record<string, unknown>;
    kind?: "error" | "problem" | "decision";
  }): Promise<RecordProblemResult> {
    const eventId = randomUUID();
    const payload = await this.requestJson<{
      incident_id?: string | null;
      samples?: Array<{
        event_id: string;
        anchor_id: string | null;
        variant_id: string | null;
        outcome: string;
      }>;
    }>("/ingest/sync", {
      method: "POST",
      body: JSON.stringify({
        kind: params.kind ?? "error",
        domain: params.domain ?? "default",
        origin: "agent",
        samples: [
          {
            event_id: eventId,
            raw_text: params.text,
            context: params.context ?? null,
            collapsed_count: 1,
          },
        ],
      }),
    });

    const sample = payload.samples?.[0];
    return {
      anchor_id: sample?.anchor_id ?? payload.incident_id ?? null,
      variant_id: sample?.variant_id ?? null,
      outcome: sample?.outcome ?? null,
      event_id: sample?.event_id ?? eventId,
    };
  }

  async recordSolution(params: {
    variant_id: string;
    text: string;
    expected_solution_id?: string | null;
    recorded_by?: string;
    reason?: string;
  }): Promise<RecordSolutionResult> {
    const url = `${this.baseUrl}/variants/${encodeURIComponent(params.variant_id)}/solutions`;
    const res = await this.fetchFn(url, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({
        text: params.text,
        recorded_by: params.recorded_by ?? "agent",
        expected_solution_id: params.expected_solution_id ?? null,
        reason: params.reason ?? null,
      }),
    });

    if (res.status === 409) {
      const problem = await safeReadProblem(res);
      return {
        conflict: true,
        current_solution_id: problem?.current_solution_id ?? null,
        message:
          "Conflict (409): solution was updated concurrently or expected_solution_id is stale. Call lookup_error to fetch the current solution_id and retry.",
      };
    }

    if (!res.ok) {
      throw await toApiError(res);
    }

    const body = (await res.json()) as { solution_id: string };
    return {
      recorded: true,
      solution_id: body.solution_id,
    };
  }

  async listDomains(): Promise<DomainItem[]> {
    return this.requestJson<DomainItem[]>("/domains", { method: "GET" });
  }

  private async requestJson<T>(path: string, init: RequestInit): Promise<T> {
    const res = await this.fetchFn(`${this.baseUrl}${path}`, {
      ...init,
      headers: {
        "content-type": "application/json",
        ...(init.headers ?? {}),
      },
    });

    if (!res.ok) {
      throw await toApiError(res);
    }

    return (await res.json()) as T;
  }
}

async function safeReadProblem(res: Response): Promise<ProblemDetails | null> {
  try {
    return (await res.json()) as ProblemDetails;
  } catch {
    return null;
  }
}

async function toApiError(res: Response): Promise<ApiError> {
  const retryAfter = res.headers.get("retry-after");
  const problem = await safeReadProblem(res);
  const parts: string[] = [];

  const failed = problem?.samples?.find((s) => s.outcome === "failed");
  if (problem?.detail) {
    parts.push(problem.detail);
  } else if (problem?.title) {
    parts.push(problem.title);
  } else {
    parts.push(`HTTP ${res.status} ${res.statusText}`.trim());
  }

  if (failed?.reason) {
    parts.push(`Ingest failed: ${failed.reason}${failed.retryable ? " (safe to retry)" : ""}.`);
  }

  if (problem?.valid_domains?.length) {
    parts.push(`Valid domains: ${problem.valid_domains.join(", ")}`);
  }

  if (res.status === 503) {
    parts.push(`Retry after ${retryAfter ?? "1"}s.`);
  }

  return new ApiError(res.status, parts.join(" "), retryAfter, problem);
}
