---
last_commit_released:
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
