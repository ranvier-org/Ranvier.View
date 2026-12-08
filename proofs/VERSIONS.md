# Toolchain

Platform: WSL, Ubuntu 24.04.4 LTS (distribution `Ubuntu`), opam 2.3.0 switch `ranvier-proofs`.
On Windows the compiled build command runs Rocq and OCaml in that distribution and runs the F# tools
with the host .NET SDK. Set `RANVIER_WSL_DISTRO` to select another distribution.

| Component | Version |
|---|---|
| OCaml | 4.14.2 (`ocaml-base-compiler`) |
| Rocq (`rocq-core`, `rocq-runtime`) | 9.1.0 |
| `rocq-stdlib` | 9.2.0 |
| stdpp (`rocq-stdpp`) | 1.13.0 |
| zarith | 1.14 |

`Ranvier.View` models pure state machines and tree/sibling transformations above the reactive core
(which already verifies graph and heap invariants in `ranvier-org/Ranvier.NET`), so Iris and HeapLang
are intentionally omitted from this repository's proof dependencies.

## Reproducing the switch

```sh
opam init --bare --disable-sandboxing --no-setup
opam switch create ranvier-proofs ocaml-base-compiler.4.14.2
eval "$(opam env --switch=ranvier-proofs)"
opam repo add rocq-released https://rocq-prover.org/opam/released
opam update
opam install -j16 rocq-core.9.1.0 rocq-stdlib.9.2.0 rocq-stdpp.1.13.0 zarith.1.14
```

## Differential check

`./build.sh proofs differential --count 400` compiles the committed `differential/engine.ml` with `ocamlopt` alone (no
Rocq or stdpp needed) and compares it against the compiled F# assemblies (`Ranvier.View`,
`Ranvier.View.Dom`, `Ranvier.View.Twin`, `Ranvier.View.WebCore`, `Ranvier.View.WebCore.Sdl`).

## Navigator site

`./build.sh proofs site` renders the theories into `site/output/` with `Nacara.Plugin.Rocq` and `FSharp.Data.Rocq`
at the version pinned in `site/Ranvier.View.Proofs.Site.fsproj`. It checks that every `Theorem` and
`Corollary` carries a `(**md **...** *)` guarantee comment (`./build.sh proofs comments`), captures
types and assumptions from the compiled `.vo` files (`rocq-capture`), and builds the static pages
under `--strict`.

The workflow `proofs-site.yml` runs the proof checks and site build on `ubuntu-latest` and uploads the built
pages as a content-addressed `proofs-site-*` artifact. The `Docs` workflow (`docs.yml`) places the
newest artifact from `main` at `/proofs/` of the GitHub Pages deployment.

## Commands

- Build: `./build.sh proofs build`
- Audit: `./build.sh proofs check`
- Navigator site: `./build.sh proofs site`
- Differential check: `./build.sh proofs differential --count 400 --seed 1`
- Run a command in the toolchain environment: `./build.sh proofs exec CMD -- ARGS`
