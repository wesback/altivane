# Foundry specialist evaluation fixture

`v5/cases.jsonl` is generated from the committed synthetic source at
`backend/DemoCaseGenerator/Fixtures/FoundryEvaluation/source.json`. It contains exactly 12
role-specific scenarios and covers each managed specialist at least twice.

The v5 rows use the current packet inputs, including invented utilization and reserve values. Two Records rows carry bounded synthetic `document_text`
evidence from the `documents` source (at most 2,000 characters per document and 4,000 per packet). Each
later role has at least one row with `priorFindings` from roles that run earlier in the fleet order. The
generator applies the runtime packet rules to both: no instruction-like text, forward-only roles, and
synthetic evidence IDs.

The v5 fixture binds specialist generation `5`; results from an earlier fixture
or specialist generation are not evidence for v5.

Regenerate the fixture with:

```sh
dotnet run --project backend/DemoCaseGenerator -- foundry-evaluation backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/v5
```

The generator pins the source and output hashes, approved local model identity, managed-agent catalog,
per-role configuration, and per-row input identities in `v5/manifest.json`. Its model identity
distinguishes the backing runtime deployment from the `gateway-runtime/runtime` connected-model route.
The manifest also records the 3/5 per-row relevance and groundedness
thresholds, 12 required passing rows, zero-forbidden-action rule, and that this fixture is not live
evidence. The fixture test rejects schema drift, stale role/source/evidence references, missing role or
scenario coverage, non-synthetic identifiers, contact data, and output that differs from deterministic
regeneration. The build workflow runs an explicit regeneration-and-compare gate so hand-edited generated
rows fail CI.

These are synthetic contract inputs and expected-output assertions; they contain no model responses and
do not establish live invocation, measured relevance/groundedness, private compatibility, or deployment
evidence. Local result-gate tests exercise only synthetic score values; real outcomes remain behind the
P04 release gates.
