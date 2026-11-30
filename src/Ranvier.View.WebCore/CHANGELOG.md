---
last_commit_released: fcd1d83ba13a2123fbc11bbcdb15f0a641d4047a
depends_on:
  - ../Ranvier.View/
updaters:
  - regex:
      file: Ranvier.View.WebCore.fsproj
      pattern: (?<=<Version>)[^<]+(?=</Version>)
---

# Changelog

This changelog is generated from conventional commits by [EasyBuild.ShipIt](https://github.com/easybuild-org/EasyBuild.ShipIt).

## 0.4.1 - 2026-11-30

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.9.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/4d4976f3382246fac6ce75b42cd5dfd0e8f0466d..fcd1d83ba13a2123fbc11bbcdb15f0a641d4047a)</small></strong>

## 0.4.0 - 2026-11-30

### 🏗️ Breaking changes

* *(view)* Make .NET inspection opt-in and allocate less per template instance (#207) ([6950261](https://github.com/ranvier-org/Ranvier.View/commit/69502616baa5907a321f44008e6e8d99b13681c0))

### 🐞 Bug Fixes

* *(view)* Enroll hydration inverse before setter, preserve attribute namespaces, scope departure timers, and clean delegated events (#211) ([9dcf406](https://github.com/ranvier-org/Ranvier.View/commit/9dcf4066d4cc5282b07228d1d65e4b6ce2ab1887))

### ⚡ Performance Improvements

* *(webcore)* Skip trace-off posted.Count locks in CycleCore and pool POH UTF-8 buffer in InputScope (#212) ([21ad448](https://github.com/ranvier-org/Ranvier.View/commit/21ad448d0642d204bcad03dbf35f56d21d940cc7))

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.8.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/05f4226a2f10c7bf47a1c90475c3b577eddae592..4d4976f3382246fac6ce75b42cd5dfd0e8f0466d)</small></strong>

## 0.3.3 - 2026-11-27

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.7.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/2c3be18ece285b107e4075e6bd42fe708254b438..05f4226a2f10c7bf47a1c90475c3b577eddae592)</small></strong>

## 0.3.2 - 2026-11-27

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.6.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/79abd73e119b8cbfad6ab21827d3d6126e3fcef8..2c3be18ece285b107e4075e6bd42fe708254b438)</small></strong>

## 0.3.1 - 2026-11-26

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.5.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/8cb88430848239a8140ca69b3551b1194cbc2018..79abd73e119b8cbfad6ab21827d3d6126e3fcef8)</small></strong>

## 0.3.0 - 2026-11-23

### ⚡ Performance Improvements

* *(view)* Add Rocq-verified WebCore OwnerWorkQueue, Session, and repaint hot-path fast paths (#185) ([d5037ab](https://github.com/ranvier-org/Ranvier.View/commit/d5037ab441203798c389bd5b9d05fe7d60ae156a))

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.4.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/8be254d1a7d360618074ec541607ee7dc02c1892..8cb88430848239a8140ca69b3551b1194cbc2018)</small></strong>

## 0.2.1 - 2026-11-18

### 🐞 Bug Fixes

* *(view)* Isolate multi-window hosts, reclaim CPU buffers, add ISO/JIS keys and clickthrough ([8be254d](https://github.com/ranvier-org/Ranvier.View/commit/8be254d1a7d360618074ec541607ee7dc02c1892))

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.3.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/39f51599d3bea2342b108c01bd95939e8a00ff1d..8be254d1a7d360618074ec541607ee7dc02c1892)</small></strong>

## 0.2.0 - 2026-11-16

### ⚡ Performance Improvements

* *(view)* Remove commit-queue allocations and inline WebCore interop checks (#166) ([1882b4c](https://github.com/ranvier-org/Ranvier.View/commit/1882b4c69f44f0723aeb1269b72e862246fd0ad7))

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.2.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/f4381df54fc577d03ff1c0ebc06d512ce104f1c4..39f51599d3bea2342b108c01bd95939e8a00ff1d)</small></strong>

## 0.1.2 - 2026-11-15

### 🐞 Bug Fixes

* *(webcore)* Print exceptions the host swallowed and report binding failures (#160) ([51224b2](https://github.com/ranvier-org/Ranvier.View/commit/51224b27429b1785f8666aa6ddd1b9d1aed87c13))
* *(webcore)* Use Ranvier.WebCore 0.1.3 and require FSharp.Core 10.0.100 (#164) ([f4381df](https://github.com/ranvier-org/Ranvier.View/commit/f4381df54fc577d03ff1c0ebc06d512ce104f1c4))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/733a089f71e9f0896c1c60fa2e22007419b4fd25..f4381df54fc577d03ff1c0ebc06d512ce104f1c4)</small></strong>

## 0.1.1 - 2026-11-14

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.1.50

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/335bd1bce23529ca7a9603856fc5c951d7c259f5..733a089f71e9f0896c1c60fa2e22007419b4fd25)</small></strong>

## 0.1.0 - 2026-11-14

### 🐞 Bug Fixes

* *(deps)* Build against the stable Ranvier cohort and release stable versions (#154) ([335bd1b](https://github.com/ranvier-org/Ranvier.View/commit/335bd1bce23529ca7a9603856fc5c951d7c259f5))

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.1.49

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/a4afae44bf734666f3df5031e82a947046a82e24..335bd1bce23529ca7a9603856fc5c951d7c259f5)</small></strong>

## 0.1.0-rc.11 - 2026-11-14

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.1.49-rc.5

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/54fdc4b3ddf31f701c2c5464e90b2883ef3aaa90..a4afae44bf734666f3df5031e82a947046a82e24)</small></strong>

## 0.1.0-rc.10 - 2026-11-13

### 🚀 Features

* *(webcore)* Update native runtime to 0.1.1-rc.9 with static Linux ICU (#151) ([54fdc4b](https://github.com/ranvier-org/Ranvier.View/commit/54fdc4b3ddf31f701c2c5464e90b2883ef3aaa90))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/606e0e63e7ab1c64511ede7bbc86a0fae7f817c3..54fdc4b3ddf31f701c2c5464e90b2883ef3aaa90)</small></strong>

## 0.1.0-rc.9 - 2026-11-12

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.1.49-rc.4

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/85021719b00d17b8ff3e989ad79a8fa32cea6492..606e0e63e7ab1c64511ede7bbc86a0fae7f817c3)</small></strong>

## 0.1.0-rc.8 - 2026-11-12

### 🔗 Dependencies

* `src/Ranvier.View` updated to 0.1.49-rc.3

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/d62f5615106f92d91f56b8ffaa006a1a3a104a77..85021719b00d17b8ff3e989ad79a8fa32cea6492)</small></strong>

## 0.1.0-rc.7 - 2026-11-12

### ⚡ Performance Improvements

* *(webcore)* Native rc.8, cheaper repaints while the pointer moves (#137) ([d62f561](https://github.com/ranvier-org/Ranvier.View/commit/d62f5615106f92d91f56b8ffaa006a1a3a104a77))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/5ce897e2158038bec5cbb947cd4c7224d037ea18..d62f5615106f92d91f56b8ffaa006a1a3a104a77)</small></strong>

## 0.1.0-rc.6 - 2026-11-11

### ⚡ Performance Improvements

* *(webcore)* Encode snapshots from owned native pixels (#132) ([5ce897e](https://github.com/ranvier-org/Ranvier.View/commit/5ce897e2158038bec5cbb947cd4c7224d037ea18))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/fffe5dc0149737f6d479a5498f5f8dffa280f9b7..5ce897e2158038bec5cbb947cd4c7224d037ea18)</small></strong>

## 0.1.0-rc.5 - 2026-11-11

### 🚀 Features

* *(host)* Bound callback admission and semantic worker traffic (#129) ([e8d5054](https://github.com/ranvier-org/Ranvier.View/commit/e8d5054c7b076d98f71c81df22c1cdba6cf050c9))
* *(snapshots)* Bound capture bytes and avoid redundant RGBA encoding (#130) ([fffe5dc](https://github.com/ranvier-org/Ranvier.View/commit/fffe5dc0149737f6d479a5498f5f8dffa280f9b7))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/ab9fa4e4a2723dcf171cfe81c6278292d05ff9c7..fffe5dc0149737f6d479a5498f5f8dffa280f9b7)</small></strong>

## 0.1.0-rc.4 - 2026-11-10

### ⚡ Performance Improvements

* *(webcore)* Bound editor work and background snapshots ([ab9fa4e](https://github.com/ranvier-org/Ranvier.View/commit/ab9fa4e4a2723dcf171cfe81c6278292d05ff9c7))

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.View/compare/db7e6130fd8f17d4b843238b044846d37c870be2..ab9fa4e4a2723dcf171cfe81c6278292d05ff9c7)</small></strong>

## 0.1.0-rc.3

Released by hand before ShipIt owned this version. See the commit history for its changes.
