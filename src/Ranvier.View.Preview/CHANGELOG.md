---
last_commit_released: 3146d8c1a0c4e194b0079e81bed5fad99b9d4cb6
include:
  - ../../Directory.Build.props
depends_on:
  - ../Ranvier.View/
updaters:
  - regex:
      file: Ranvier.View.Preview.fsproj
      pattern: (?<=<Version>)[^<]+(?=</Version>)
pre_release: alpha
---

# Changelog

This changelog is generated from conventional commits by [EasyBuild.ShipIt](https://github.com/easybuild-org/EasyBuild.ShipIt).

## 0.1.0-alpha.0

Not released. The first release is cut by ShipIt.
