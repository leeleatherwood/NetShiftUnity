# Documentation

The public documentation site, published to GitHub Pages from `main` by
`.github/workflows/docs.yml`.

Internal planning documents live in `/docs/`, which is gitignored and deliberately not published.
Nothing in there should move here without being rewritten for an external reader.

## Local preview

```bash
pip install mkdocs-material
cd Documentation && mkdocs serve
```

`mkdocs serve` is the same renderer CI uses, with live reload — what you see locally is what ships.
The markdown also reads fine raw on GitHub, which is the other half of why the source is markdown and
not HTML.

## Layout

| Path | What it is |
|---|---|
| `mkdocs.yml` | Site config. `docs_dir` points at `content/`, not a `docs/` folder. |
| `content/` | The pages. Plain markdown. |
| `content/_generated/` | Fragments written by `scripts/docs_sync.sh`. Do not edit by hand. |
| `site/` | Build output. Gitignored. |

## Two rules that keep this honest

**Never paste code into a page.** Transclude it:

```markdown
--8<-- "Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart/QuickStartCharacter.cs"
```

`pymdownx.snippets` runs with `check_paths: true`, so a renamed or deleted source file fails the
build (verified: `mkdocs build --strict` exits 1) instead of publishing an empty code block. The
samples on the site are therefore the same files `verify_compile.sh` compiles,
`quickstart_ratchet.sh` measures and `SampleContractTests` drives.

**Never type a number into a page.** Generate it:

```bash
./scripts/docs_sync.sh          # regenerate content/_generated/
./scripts/docs_sync.sh --check  # what CI runs; fails if the committed fragments drifted
```

The line counts come from `ci/quickstart_baseline.txt` — the ratchet's own baseline — so the site
cannot advertise a figure the gate does not enforce. The competitor table comes from
`scripts/comparison_measure.sh`, which fetches each competitor's official sample pinned to a commit
SHA. That one needs network, so `--check` skips it unless you pass `--with-network`; re-run it
locally when you want the table refreshed.

## Writing for this audience

The C# source references the Rust core constantly and by file path — `NetShiftCore/src/...` — and
those comments are worth keeping where they are. But `NetShiftCore/` is closed and source-available
to customers only, so a public page citing a path the reader cannot open is at best useless.

Document core **behaviour** here: the interpolation ladder, the rewind contract, what the AOI
guarantees. Leave the file paths in the C# source, where the audience can act on them.
