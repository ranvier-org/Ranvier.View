---
last_commit_released: 2cd06e74de21fa5d6a83cdc2c5fa166c0228c95f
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

## 0.2.0 - 2026-12-03

### 🚀 Features

* *(hmr)* A windowless preview host that streams frames to the editor's panel (#234) ([2cd06e7](https://github.com/ranvier-org/Ranvier.View/commit/2cd06e74de21fa5d6a83cdc2c5fa166c0228c95f))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/e4c80d1bc844b933b3a90b6d164a21cc28fa17ed..2cd06e74de21fa5d6a83cdc2c5fa166c0228c95f)</small></strong>

## 0.1.1 - 2026-12-02

### 🐞 Bug Fixes

* *(hmr)* Preview host findings of audit pass 1 (#224) ([14f5e8c](https://github.com/ranvier-org/Ranvier.View/commit/14f5e8cb8f26bdb09a1e4ebb7d23fb54ac6b1d70))
* *(hmr)* Preview host findings of audit pass 2 (#226) ([5d4bf99](https://github.com/ranvier-org/Ranvier.View/commit/5d4bf99507117aebbc9067ae8cc9091e6ca45c24))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/f1874b8cf82267fe3f298cfdb155fb8b590efedb..e4c80d1bc844b933b3a90b6d164a21cc28fa17ed)</small></strong>

## 0.1.0 - 2026-12-01

### 🚀 Features

* *(preview)* Live component preview host (Ranvier.View.Preview, Hmr preview mode) (#221) ([f1874b8](https://github.com/ranvier-org/Ranvier.View/commit/f1874b8cf82267fe3f298cfdb155fb8b590efedb))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/3146d8c1a0c4e194b0079e81bed5fad99b9d4cb6..f1874b8cf82267fe3f298cfdb155fb8b590efedb)</small></strong>

## 0.1.0-alpha.0

Not released. The first release is cut by ShipIt.
