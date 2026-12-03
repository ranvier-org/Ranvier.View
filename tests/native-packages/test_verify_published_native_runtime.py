"""Hermetic package-cache/output checks; no NuGet downloads or native execution."""
import copy
import hashlib
import os
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[2]
LAUNCHER = ["cmd", "/d", "/c", str(ROOT / "build.cmd")] if os.name == "nt" else [str(ROOT / "build.sh")]
COMMAND = [*LAUNCHER, "verify-published-native-runtime"]
MAC_LIBRARIES = {"libRanvierWebCoreHost.dylib", "libWebCore.dylib", "libJavaScriptCore.dylib", "libWebGPU.dylib"}


def verify_runtime(assets, output, *, native_version, view_package, view_version, flavor, abi, rid="win-x64"):
    result = subprocess.run([*COMMAND, "--assets", str(assets), "--output", str(output), "--native-version",
                             native_version, "--view-package", view_package, "--view-version", view_version,
                             "--flavor", flavor, "--abi", str(abi), "--rid", rid], cwd=ROOT, capture_output=True, text=True)
    if result.returncode:
        raise ValueError(result.stderr + result.stdout)
    return next(json.loads(line) for line in result.stdout.splitlines() if line.startswith("{"))

# Sample cohort identity for the synthetic package fixtures. Arbitrary: the verifier logic is
# version- and ABI-agnostic, and nothing here tracks the current release.
VERSION = '0.1.1-sample.1'
VIEW = 'Ranvier.View.WebCore.Sdl.Traced'
VIEW_VERSION = '0.1.0-test.1'
GPU = 'Ranvier.WebCore.Native.win-x64'
SLIM = 'Ranvier.WebCore.Native.Cpu.win-x64'
META_DEPENDENCIES = sorted("Ranvier.WebCore.Native." + rid for rid in ("linux-x64", "linux-arm64", "osx-arm64", "win-x64", "Cpu.win-arm64"))
ABI = 7


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value), encoding='utf-8')


class PackageFixture:
    def __init__(self, root, flavor='slim', rid='win-x64', abi=ABI):
        self.root = root
        self.cache = root / 'cache'
        self.output = root / 'output'
        self.output.mkdir()
        self.assets_path = root / 'project.assets.json'
        self.flavor = flavor
        self.rid = rid
        self.abi = abi
        gpu = 'Ranvier.WebCore.Native.' + rid
        slim = 'Ranvier.WebCore.Native.Cpu.' + rid
        self.manifests = {}
        self.package_roots = {}
        libraries = {}
        target = {}
        base = {}
        for package in [VIEW, 'Ranvier.WebCore', 'Ranvier.WebCore.Native', *META_DEPENDENCIES]:
            version = VIEW_VERSION if package == VIEW else VERSION
            key = package + '/' + version
            libraries[key] = {'type': 'package', 'path': key.lower()}
            target[key] = {'type': 'package'}
            base[key] = {'type': 'package'}
        target['Ranvier.WebCore.Native/' + VERSION]['dependencies'] = {dependency: VERSION for dependency in META_DEPENDENCIES}
        base['Ranvier.WebCore.Native/' + VERSION] = copy.deepcopy(target['Ranvier.WebCore.Native/' + VERSION])
        for package in ['Ranvier.Dom.Traced/0.1.0-alpha.2', 'Fable.Core/5.3.0']:
            libraries[package] = {'type': 'package', 'path': package.lower()}
            target[package] = {'type': 'package'}
            base[package] = {'type': 'package'}
        for package, kind in [(gpu, 'gpu'), (slim, 'slim')]:
            if kind == 'slim' and flavor != 'slim':
                continue
            key = package + '/' + VERSION
            package_root = self.cache / key.lower()
            native = package_root / f'runtimes/{rid}/native'
            names = (['libRanvierWebCoreHost.dylib', 'libWebCore.dylib', 'libJavaScriptCore.dylib', 'libWebGPU.dylib']
                     if rid == 'osx-arm64' else ['RanvierWebCoreHost.dll', 'WebCore.dll'])
            names += [f'WebKit.resources/data/{i:03}.bin' for i in range(315)]
            if kind == 'gpu':
                names += ['libEGL.dylib', 'libGLESv2.dylib'] if rid == 'osx-arm64' else ['libEGL.dll', 'libGLESv2.dll']
            records = []
            for index, name in enumerate(names):
                content = f'{kind}:{index:04}'.encode()
                path = native / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(content)
                records.append({'name': name, 'bytes': len(content), 'sha256': hashlib.sha256(content).hexdigest()})
                if kind == flavor:
                    destination = self.output / name
                    destination.parent.mkdir(parents=True, exist_ok=True)
                    destination.write_bytes(content)
            manifest = {'flavor': kind, 'rid': rid, 'version': VERSION, 'webkit': 'b' * 40, 'abi': abi,
                        'source': {'dirty': False, 'commit': 'a' * 40}, 'files': records, 'total_bytes': sum(record['bytes'] for record in records)}
            self.manifests[kind] = manifest
            self.package_roots[kind] = package_root
            write_json(package_root / 'manifest.json', manifest)
            write_json(package_root / '.nupkg.metadata', {'source': 'https://api.nuget.org/v3/index.json'})
            libraries[key] = {'type': 'package', 'path': key.lower()}
            active = kind == flavor
            payload = {f'runtimes/{rid}/native/' + record['name']: {} for record in records}
            build = {'buildTransitive/' + package + '.targets': {}}
            target[key] = {'type': 'package', **({'native': payload, 'build': build} if active else {})}
            base[key] = {'type': 'package', **({'runtimeTargets': payload, 'build': build} if active else {})}
        self.assets = {'targets': {'net10.0': base, 'net10.0/' + rid: target}, 'libraries': libraries, 'packageFolders': {str(self.cache): {}}}

    def save(self):
        write_json(self.assets_path, self.assets)
        for kind, manifest in self.manifests.items():
            write_json(self.package_roots[kind] / 'manifest.json', manifest)

    def verify(self):
        self.save()
        return verify_runtime(self.assets_path, self.output, native_version=VERSION,
                                     view_package=VIEW, view_version=VIEW_VERSION, flavor=self.flavor, abi=self.abi,
                                     **({'rid': self.rid} if self.rid != 'win-x64' else {}))


class RuntimeVerification(unittest.TestCase):
    def test_mac_library_names_match_inspected_public_package(self):
        fixture = json.loads((Path(__file__).parent / 'fixtures/cocoa-native-library-closure.json').read_text())
        self.assertEqual(MAC_LIBRARIES, set(fixture['publicSlim']['libraries']))
        self.assertEqual(MAC_LIBRARIES | {'libEGL.dylib', 'libGLESv2.dylib'}, set(fixture['privateGpu']['libraries']))

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)

    def tearDown(self):
        self.directory.cleanup()

    def fixture(self, flavor='slim'):
        return PackageFixture(self.root, flavor)

    def test_verifier_requires_expected_cohort_abi(self):
        fixture = self.fixture()
        fixture.save()
        with self.assertRaises(TypeError):
            verify_runtime(fixture.assets_path, fixture.output, native_version=VERSION,
                                  view_package=VIEW, view_version=VIEW_VERSION, flavor=fixture.flavor)

    def test_manifest_must_match_requested_cohort_abi(self):
        fixture = self.fixture()
        fixture.manifests['slim']['abi'] = ABI - 1
        with self.assertRaisesRegex(ValueError, f'ABI must be {ABI}'):
            fixture.verify()

    def test_cli_requires_expected_cohort_abi(self):
        completed = subprocess.run(
            [*COMMAND, '--assets', 'unused', '--output', 'unused',
             '--native-version', VERSION, '--view-package', VIEW, '--view-version', VIEW_VERSION,
             '--flavor', 'slim'],
            capture_output=True, text=True, check=False)
        self.assertNotEqual(completed.returncode, 0)
        self.assertIn('--abi', completed.stderr + completed.stdout)

    def test_workflow_requires_and_passes_expected_cohort_abi(self):
        workflow = (Path(__file__).resolve().parents[2] /
                    '.github/workflows/published-native-packages.yml').read_text(encoding='utf-8')
        view_input = workflow.split('view_package_version:', 1)[1].split('sdl_package_version:', 1)[0]
        sdl_input = workflow.split('sdl_package_version:', 1)[1].split('native_runtime_version:', 1)[0]
        runtime_input = workflow.split('native_runtime_version:', 1)[1].split('native_abi:', 1)[0]
        self.assertIn('native_runtime_version:', workflow)
        self.assertIn('native_abi:', workflow)
        self.assertIn('required: true', view_input)
        self.assertIn('required: true', sdl_input)
        self.assertIn('required: true', runtime_input)
        self.assertIn('NativeViewPackageVersion: ${{ inputs.view_package_version }}', workflow)
        self.assertIn('NativeSdlPackageVersion: ${{ inputs.sdl_package_version }}', workflow)
        self.assertIn('NativeRuntimePackageVersion: ${{ inputs.native_runtime_version }}', workflow)
        self.assertIn("NativeRuntimeAbi: ${{ inputs.native_abi }}", workflow)
        self.assertEqual(workflow.count('--abi "$env:NativeRuntimeAbi"'), 2)
        self.assertEqual(workflow.count('--view-version "$version"'), 2)

    def test_public_consumer_defaults_match_allocated_native_preview_and_abi(self):
        root = Path(__file__).resolve().parents[2]
        backend = ET.parse(root / 'src/Ranvier.View.WebCore/Ranvier.View.WebCore.fsproj').getroot()
        fixture = ET.parse(root / 'tests/native-packages/Directory.Build.props').getroot()
        backend_version = backend.findtext(".//RanvierWebCoreNativeVersion")
        consumer_version = fixture.findtext(".//NativeRuntimePackageVersion")
        self.assertTrue(backend_version)
        # The consumer fixture reads its default from the backend project at evaluation time; it
        # carries no literal copy. Evaluating the property is covered by the MSBuild fixtures.
        self.assertIn('RanvierWebCoreNativeVersion', consumer_version)
        self.assertIsNone(fixture.find('.//NativeRuntimeAbi'))
        self.assertEqual(backend.find(".//RanvierWebCoreNativeVersion").attrib.get('Condition'),
                         "'$(RanvierWebCoreNativeVersion)' == ''")
        backend_text = (root / 'src/Ranvier.View.WebCore/Ranvier.View.WebCore.fsproj').read_text(encoding='utf-8')
        self.assertIn("<UseLocalRanvierWebCore Condition=\"'$(UseLocalRanvierWebCore)' == ''\">false", backend_text)
        self.assertIn("<ProjectReference Include=\"$(RanvierWebCoreRoot)/src/Ranvier.WebCore/Ranvier.WebCore.fsproj\" />",
                      backend_text)
        self.assertIn("<ItemGroup Condition=\"'$(RanvierWebCoreNativeDir)' == ''\">", backend_text)
        sdl_readme = (root / 'src/Ranvier.View.WebCore.Sdl/README.md').read_text(encoding='utf-8')
        self.assertEqual(sdl_readme.count(f'Version="[{backend_version}]"'), 2)
        sdl_version = ET.parse(root / 'src/Ranvier.View.WebCore.Sdl/Ranvier.View.WebCore.Sdl.fsproj').getroot().findtext('.//Version')
        self.assertIn(f'dotnet add package Ranvier.View.WebCore.Sdl --version {sdl_version}', sdl_readme)
        self.assertIn("<NativeRuntimePackageVersion Condition=\"'$(NativeRuntimePackageVersion)' == ''\">",
                      (root / 'tests/native-packages/Directory.Build.props').read_text(encoding='utf-8'))

    def test_staged_release_plan_matches_project_metadata(self):
        """While a release is staged, its plan file must agree with the project metadata."""
        root = Path(__file__).resolve().parents[2]
        view_version = ET.parse(root / 'src/Ranvier.View/Ranvier.View.fsproj').getroot().findtext('.//Version')
        plan_path = root / 'docs/research/native-api-delivery' / f'views-{view_version}-plan.json'
        if not plan_path.exists():
            self.skipTest('no staged release plan for the current View version')
        plan = json.loads(plan_path.read_text())
        backend = ET.parse(root / 'src/Ranvier.View.WebCore/Ranvier.View.WebCore.fsproj').getroot()
        self.assertEqual(plan['nativeVersion'], backend.findtext('.//RanvierWebCoreNativeVersion'))
        self.assertIsInstance(plan['nativeAbi'], int)
        self.assertIsInstance(plan['nativeDeclarations'], int)
        for project in ['Ranvier.View', 'Ranvier.View.Dom', 'Ranvier.View.WebCore', 'Ranvier.View.WebCore.Sdl']:
            version = ET.parse(root / 'src' / project / (project + '.fsproj')).getroot().findtext('.//Version')
            self.assertEqual(version, plan['webCoreViewVersion' if 'WebCore' in project else 'viewVersion'])
        self.assertTrue(plan['mergeGates'])
        self.assertTrue(plan['publicationGates'])

    def test_cpu_checks_every_one_of_317_manifest_files(self):
        self.assertEqual(self.fixture().verify()['files'], 317)

    def test_gpu_selects_the_default_runtime(self):
        self.assertEqual(self.fixture('gpu').verify()['files'], 319)

    def test_gpu_rejects_any_cpu_runtime_assets(self):
        fixture = self.fixture('gpu')
        fixture.assets['targets']['net10.0/win-x64'][SLIM + '/' + VERSION] = {'type': 'package', 'native': {'unexpected.dll': {}}}
        with self.assertRaisesRegex(ValueError, 'selected CPU'):
            fixture.verify()

    def test_mac64_slim_and_gpu_validate_complete_matching_public_payloads(self):
        for kind, count in [('slim', 319), ('gpu', 321)]:
            root = self.root / kind
            root.mkdir()
            result = PackageFixture(root, kind, 'osx-arm64', 64).verify()
            self.assertEqual((result['rid'], result['abi'], result['files']), ('osx-arm64', 64, count))

    def test_mac64_rejects_wrong_rid_abi_gpu_assets_and_mismatched_engine_source(self):
        for index, mutation in enumerate(['rid', 'abi', 'gpu', 'source']):
            root = self.root / str(index)
            root.mkdir()
            fixture = PackageFixture(root, 'slim', 'osx-arm64', 64)
            if mutation in ('rid', 'abi'):
                fixture.manifests['slim'][mutation] = 'win-x64' if mutation == 'rid' else ABI
            elif mutation == 'gpu':
                fixture.assets['targets']['net10.0']['Ranvier.WebCore.Native.osx-arm64/' + VERSION]['native'] = {'unexpected.dylib': {}}
            else:
                fixture.manifests['gpu']['source']['commit'] = 'c' * 40
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                fixture.verify()

    def test_mac64_rejects_missing_angle_output_library(self):
        fixture = PackageFixture(self.root, 'gpu', 'osx-arm64', 64)
        (fixture.output / 'libGLESv2.dylib').unlink()
        with self.assertRaisesRegex(ValueError, 'missing'):
            fixture.verify()

    def test_mac64_slim_rejects_unlisted_gpu_output_library(self):
        fixture = PackageFixture(self.root, 'slim', 'osx-arm64', 64)
        (fixture.output / 'libEGL.dylib').write_bytes(b'unlisted')
        with self.assertRaisesRegex(ValueError, 'Unexpected GPU'):
            fixture.verify()

    def test_mixed_view_modes_in_any_graph_are_rejected(self):
        for index, package in enumerate(['Ranvier.View.WebCore', 'Ranvier.View.WebCore.Sdl', 'Ranvier.View.Dom', 'Ranvier.Dom']):
            root = self.root / str(index)
            root.mkdir()
            fixture = PackageFixture(root, 'gpu', 'osx-arm64', 64)
            fixture.assets['targets']['net10.0'][package.upper() + '/0.1.0-test.1'] = {'type': 'package'}
            with self.subTest(package=package), self.assertRaisesRegex(ValueError, 'opposing'):
                fixture.verify()

    def test_last_resource_hash_is_checked_even_when_size_matches(self):
        fixture = self.fixture()
        path = fixture.output / fixture.manifests['slim']['files'][-1]['name']
        path.write_bytes(b'X' * path.stat().st_size)
        with self.assertRaisesRegex(ValueError, 'hash'):
            fixture.verify()

    def test_missing_output_resource(self):
        fixture = self.fixture()
        (fixture.output / fixture.manifests['slim']['files'][-1]['name']).unlink()
        with self.assertRaisesRegex(ValueError, 'missing'):
            fixture.verify()

    def test_manifest_identity_cleanliness_and_totals(self):
        mutations = [('rid', 'linux-x64'), ('version', '0.0.0'), ('flavor', 'gpu'), ('abi', 20),
                     ('webkit', ''), ('total_bytes', 0), ('source', {'dirty': True, 'commit': 'a' * 40}),
                     ('source', {'dirty': False, 'commit': 'private'})]
        for index, (field, value) in enumerate(mutations):
            with self.subTest(field=field, value=value):
                root = self.root / str(index)
                root.mkdir()
                fixture = PackageFixture(root)
                fixture.manifests['slim'][field] = value
                with self.assertRaises(ValueError):
                    fixture.verify()

    def test_gpu_and_slim_must_share_source_and_webkit(self):
        for index, field in enumerate(['source', 'webkit']):
            with self.subTest(field=field):
                root = self.root / str(index)
                root.mkdir()
                fixture = PackageFixture(root, 'slim')
                fixture.manifests['gpu'][field] = {'dirty': False, 'commit': 'c' * 40} if field == 'source' else 'c' * 40
                with self.assertRaisesRegex(ValueError, 'cohort'):
                    fixture.verify()

    def test_slim_rejects_any_default_gpu_runtime_or_build_assets(self):
        for index, section in enumerate(['native', 'runtime', 'runtimeTargets', 'build', 'buildTransitive', 'buildMultiTargeting']):
            with self.subTest(section=section):
                root = self.root / str(index)
                root.mkdir()
                fixture = PackageFixture(root, 'slim')
                fixture.assets['targets']['net10.0'][GPU + '/' + VERSION][section] = {'unexpected.dll': {}}
                with self.assertRaisesRegex(ValueError, 'suppressed'):
                    fixture.verify()

    def test_gpu_assets_must_select_the_gpu_payload(self):
        fixture = self.fixture('gpu')
        fixture.assets['targets']['net10.0/win-x64'][GPU + '/' + VERSION].pop('native')
        with self.assertRaisesRegex(ValueError, 'selected'):
            fixture.verify()

    def test_meta_keeps_all_five_rids(self):
        for index, dependency in enumerate(['Ranvier.WebCore.Native.linux-arm64', 'Ranvier.WebCore.Native.Cpu.win-arm64']):
            with self.subTest(dependency=dependency):
                root = self.root / str(index)
                root.mkdir()
                fixture = PackageFixture(root, 'gpu')
                fixture.assets['targets']['net10.0/win-x64']['Ranvier.WebCore.Native/' + VERSION]['dependencies'].pop(dependency)
                with self.assertRaisesRegex(ValueError, 'five'):
                    fixture.verify()

    def test_wrong_view_version(self):
        fixture = self.fixture()
        fixture.assets['targets']['net10.0/win-x64'][VIEW + '/0.0.0'] = fixture.assets['targets']['net10.0/win-x64'].pop(VIEW + '/' + VIEW_VERSION)
        with self.assertRaisesRegex(ValueError, 'version'):
            fixture.verify()

    def test_no_project_reference_can_replace_a_published_package(self):
        fixture = self.fixture()
        fixture.assets['libraries']['local/1.0.0'] = {'type': 'project'}
        with self.assertRaisesRegex(ValueError, 'project reference'):
            fixture.verify()

    def test_native_graph_rejects_browser_bindings_but_permits_fable_core(self):
        for index, package in enumerate(['Xantham.Fable.Core.TS', 'Xantham.Other', 'Fable.Ranvier', 'Fable.Ranvier.Dom', 'Fable.Ranvier.Dom.Traced']):
            with self.subTest(package=package):
                root = self.root / str(index)
                root.mkdir()
                fixture = PackageFixture(root)
                fixture.assets['libraries'][package + '/1.0.0'] = {'type': 'package'}
                with self.assertRaisesRegex(ValueError, 'browser packages'):
                    fixture.verify()

    def test_native_contracts_must_resolve_shared_dom(self):
        fixture = self.fixture()
        fixture.assets['targets']['net10.0/win-x64'].pop('Ranvier.Dom.Traced/0.1.0-alpha.2')
        with self.assertRaisesRegex(ValueError, 'contracts'):
            fixture.verify()

    def test_selected_cache_must_come_from_official_nuget(self):
        fixture = self.fixture()
        write_json(fixture.package_roots['slim'] / '.nupkg.metadata', {'source': 'C:/local-packs'})
        with self.assertRaisesRegex(ValueError, 'official'):
            fixture.verify()

    def test_cache_payload_must_match_manifest_too(self):
        fixture = self.fixture()
        record = fixture.manifests['slim']['files'][-1]
        path = fixture.package_roots['slim'] / 'runtimes/win-x64/native' / record['name']
        path.write_bytes(b'Y' * path.stat().st_size)
        with self.assertRaisesRegex(ValueError, 'hash'):
            fixture.verify()

    def test_manifest_paths_are_safe_and_case_unique(self):
        for index, name in enumerate(['../escape', 'C:/escape', 'WebKit.resources\\escape', 'WebKit.resources/file.']):
            with self.subTest(name=name):
                root = self.root / str(index)
                root.mkdir()
                fixture = PackageFixture(root)
                fixture.manifests['slim']['files'][-1]['name'] = name
                with self.assertRaises(ValueError):
                    fixture.verify()
        fixture = self.fixture()
        fixture.manifests['slim']['files'][-1]['name'] = 'WEBCORE.DLL'
        with self.assertRaisesRegex(ValueError, 'duplicate'):
            fixture.verify()

    def test_unlisted_package_or_output_resources_are_rejected(self):
        fixture = self.fixture()
        extra = fixture.output / 'WebKit.resources/leftover.bin'
        extra.write_bytes(b'extra')
        with self.assertRaisesRegex(ValueError, 'resource'):
            fixture.verify()
        extra.unlink()
        extra = fixture.package_roots['slim'] / 'runtimes/win-x64/native/leftover.dll'
        extra.write_bytes(b'extra')
        with self.assertRaisesRegex(ValueError, 'manifest'):
            fixture.verify()


if __name__ == '__main__':
    unittest.main()
