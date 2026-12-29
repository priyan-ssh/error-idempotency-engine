#!/usr/bin/env python3
"""Generate golden reference embeddings using sentence-transformers all-MiniLM-L6-v2."""

import json
import os
from pathlib import Path
from sentence_transformers import SentenceTransformer

TEXTS = [
    "connection refused to postgres on localhost",
    "psql failed to connect to database server",
    "out of memory killer terminated process",
    "kernel panic unable to mount root fs",
    "tls certificate expired for api endpoint",
    "pm hibernation failed io error on device",
]


def main() -> None:
    repo_root = Path(__file__).resolve().parent.parent
    out_path = repo_root / "tests" / "IdempotencyEngine.Tests" / "Fixtures" / "golden_embeddings.json"
    out_path.parent.mkdir(parents=True, exist_ok=True)

    model = SentenceTransformer("sentence-transformers/all-MiniLM-L6-v2", device="cpu")
    embeddings = model.encode(TEXTS, normalize_embeddings=True)

    items = []
    for text, vec in zip(TEXTS, embeddings):
        items.append({
            "text": text,
            "embedding": [float(x) for x in vec.tolist()],
        })

    payload = {
        "model": "all-MiniLM-L6-v2",
        "dimensions": int(embeddings.shape[1]),
        "items": items,
    }

    out_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {len(items)} golden embeddings to {out_path}")


if __name__ == "__main__":
    main()
