---
last_commit_released: f1874b8cf82267fe3f298cfdb155fb8b590efedb
include:
  - ../../Directory.Build.props
depends_on:
  - ../Ranvier.View/
updaters:
  - regex:
      file: Ranvier.View.Preview.fsproj
      pattern: (?<=<Version>)[^<]+(?=</Version>)
---

# Changelog

This changelog is generated from conventional commits by [EasyBuild.ShipIt](https://github.com/easybuild-org/EasyBuild.ShipIt).

## 0.1.0 - 2026-12-01

### 🚀 Features

* *(preview)* Live component preview host (Ranvier.View.Preview, Hmr preview mode) (#221) ([f1874b8](https://github.com/ranvier-org/Ranvier.View/commit/f1874b8cf82267fe3f298cfdb155fb8b590efedb))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/3146d8c1a0c4e194b0079e81bed5fad99b9d4cb6..f1874b8cf82267fe3f298cfdb155fb8b590efedb)</small></strong>

## 0.1.0-alpha.0

Not released. The first release is cut by ShipIt.
