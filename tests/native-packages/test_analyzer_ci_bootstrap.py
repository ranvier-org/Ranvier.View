import hashlib
import json
from pathlib import Path
import runpy
import shutil
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[2]
helper = runpy.run_path(str(ROOT / '.github/scripts/analyzer_ci_feed.py'))


class AnalyzerBootstrap(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.source = 'a' * 40
        self.compiler = b'pinned compiler'
        self.feed = self.root / 'feed'
        self.feed.mkdir()
        project = self.root / 'tools/Ranvier.Analyzers.Host'
        (project / 'tests').mkdir(parents=True)
        (project / 'Ranvier.Analyzers.Host.csproj').write_text('<Project><PropertyGroup><Version>0.1.0-preview.1</Version></PropertyGroup></Project>')
        (project / 'vendor-spec.json').write_text(json.dumps(dict(compilerSha256=hashlib.sha256(self.compiler).hexdigest())))
        analyzer = self.root / 'tools/Ranvier.Analyzers'
        analyzer.mkdir()
        (analyzer / 'Ranvier.Analyzers.fsproj').write_text('<Project><PropertyGroup><Version>0.1.1-preview.2</Version></PropertyGroup></Project>')
        shutil.copy2(ROOT / 'nuget.config', self.root / 'nuget.config')
        adapter = ROOT / 'tools/Ranvier.Analyzers.Host/tests/write_repository_nuget_config.py'
        (project / 'tests' / adapter.name).write_text(
            f'import runpy\nglobals().update(runpy.run_path({str(adapter)!r}))\n', encoding='utf-8')
        self.package = self.feed / 'renamed.nupkg'
        self.write_package()
        with zipfile.ZipFile(self.feed / 'analyzer.nupkg', 'w') as archive:
            archive.writestr('analyzer.nuspec', '<package><metadata><id>Ranvier.Analyzers</id>'
                             '<version>0.1.1-preview.2</version><repository commit="' + self.source + '"/></metadata></package>')

    def write_package(self, source=None, compiler=None):
        with zipfile.ZipFile(self.package, 'w') as archive:
            archive.writestr('host.nuspec', '<package><metadata><id>Ranvier.Analyzers.Host</id>'
                             '<version>0.1.0-preview.1</version><repository commit="' + (source or self.source) + '"/></metadata></package>')
            archive.writestr('tools/net10.0/any/FSharp.Compiler.Service.dll', self.compiler if compiler is None else compiler)

    def test_exact_source_host_is_the_only_private_route_and_public_feeds_survive(self):
        helper['record'](self.root, self.feed, self.source)
        output = self.root / 'restore.config'
        helper['configure'](self.root, self.feed, output, self.source)
        config = ET.parse(output).getroot()
        sources = {x.get('key'): x.get('value') for x in config.find('packageSources').findall('add')}
        self.assertIn('nuget.org', sources)
        self.assertIn('partas-build', sources)
        self.assertIn('xantham-cloudsmith', sources)
        mapping = config.find('packageSourceMapping').findall('packageSource')
        private = next(x for x in mapping if x.get('key') == 'ci-analyzer-host')
        self.assertEqual([x.get('pattern') for x in private], ['Ranvier.Analyzers.Host', 'Ranvier.Analyzers'])

    def test_other_source_compiler_or_extra_package_is_rejected(self):
        for source, compiler in [('b' * 40, self.compiler), (self.source, b'changed compiler')]:
            with self.subTest(source=source, compiler=compiler):
                self.write_package(source, compiler)
                with self.assertRaises(ValueError):
                    helper['record'](self.root, self.feed, self.source)
        self.write_package()
        shutil.copy2(self.package, self.feed / 'extra.nupkg')
        with self.assertRaises(ValueError):
            helper['record'](self.root, self.feed, self.source)

    def test_changed_package_cannot_use_an_old_producer_receipt(self):
        helper['record'](self.root, self.feed, self.source)
        with zipfile.ZipFile(self.package, 'a') as archive:
            archive.writestr('new-payload', b'changed after upload')
        with self.assertRaisesRegex(ValueError, 'changed after'):
            helper['configure'](self.root, self.feed, self.root / 'restore.config', self.source)

    def test_ci_analyzer_restores_require_the_shared_bootstrap_before_building(self):
        text = (ROOT / '.github/workflows/ci.yml').read_text()
        import re
        for job in ['views', 'analyze', 'packages']:
            with self.subTest(job=job):
                match = re.search(r'(?ms)^  ' + job + r':\n(.*?)(?=^  [A-Za-z0-9_-]+:|\Z)', text)
                self.assertIsNotNone(match)
                block = match.group(1)
                self.assertIn('needs: analyzer-bootstrap', block)
                first_command = re.search(r'\brun:\s+(?:dotnet\b|(?:bash\s+)?\./build\.sh\b)', block)
                self.assertIsNotNone(first_command)
                self.assertLess(block.index('uses: ./.github/actions/use-analyzer-bootstrap'), first_command.start())
        views = re.search(r'(?ms)^  views:\n(.*?)(?=^  [A-Za-z0-9_-]+:|\Z)', text).group(1)
        self.assertIn('group: [view, sugar, motion, hydration, arms, analyzers]', views)

    def test_cold_bootstrap_uses_the_reviewed_compiler_workspace(self):
        import re
        qualification = (ROOT / '.github/workflows/analyzer-host.yml').read_text()
        ci = (ROOT / '.github/workflows/ci.yml').read_text()
        bootstrap = re.search(r'(?ms)^  analyzer-bootstrap:\n(.*?)(?=^  [A-Za-z0-9_-]+:|\Z)', ci).group(1)
        qualified_work = re.search(r'analyzer-compiler --work (\S+)', qualification).group(1)
        bootstrap_work = re.search(r'analyzer-compiler --work (\S+)', bootstrap).group(1)
        self.assertEqual(bootstrap_work, qualified_work)
        compiler = qualified_work + '/source/artifacts/bin/FSharp.Compiler.Service/Release/netstandard2.0/FSharp.Compiler.Service.dll'
        self.assertIn('path: ' + compiler, bootstrap)
        self.assertIn('compiler="$GITHUB_WORKSPACE/' + compiler + '"', bootstrap)

    def test_cold_bootstrap_installs_the_sdk_the_compiler_producer_requires(self):
        import re
        producer = (ROOT / 'Build/AnalyzerCompiler.fs').read_text()
        sdk = re.search(r'(?m)^let SDK = "([^"]+)"$', producer).group(1)
        ci = (ROOT / '.github/workflows/ci.yml').read_text()
        bootstrap = re.search(r'(?ms)^  analyzer-bootstrap:\n(.*?)(?=^  [A-Za-z0-9_-]+:|\Z)', ci).group(1)
        setup = bootstrap[:bootstrap.index('analyzer-compiler --work')]
        self.assertIn("dotnet-version: '" + sdk + "'", setup)

    def test_core_source_and_css_package_versions_match_their_release_closures(self):
        ci = (ROOT / '.github/workflows/ci.yml').read_text()
        qualification = (ROOT / '.github/workflows/analyzer-host.yml').read_text()
        for workflow in (ci, qualification):
            self.assertIn('ref: ${{ steps.core.outputs.commit }}', workflow)
            self.assertNotRegex(workflow, r'[0-9a-f]{40}')
        self.assertIn('$env:CORE_COMMIT', qualification)
        self.assertIn("values['version'] != dom_version", qualification)
        self.assertIn('<RanvierDomVersion>', qualification)
        self.assertNotRegex(qualification, r"values\['version'\] != '")
        for project in (ROOT / 'fable/Ranvier.View.Anime.Tests/Ranvier.View.Anime.Tests.fsproj',
                        ROOT / 'docs/samples/css-anime/Ranvier.Docs.CssAnime.fsproj'):
            for item in ET.parse(project).getroot().iter('PackageReference'):
                if item.get('Include') == 'Ranvier.Css.Bindings':
                    self.assertEqual(item.get('Version'), '$(RanvierCssBindingsVersion)')
                if item.get('Include') == 'Ranvier.Css.View':
                    self.assertEqual(item.get('Version'), '$(RanvierCssViewVersion)')
        generated = (ROOT / 'fable/Ranvier.View.Anime.Tests/typecheck.mjs').read_text()
        self.assertEqual(generated.count('Version="$(RanvierCssBindingsVersion)"'), 1)
        self.assertEqual(generated.count('Version="$(RanvierCssViewVersion)"'), 1)
        self.assertNotIn('Version="$(RanvierCssVersion)"', generated)


if __name__ == '__main__':
    unittest.main()
