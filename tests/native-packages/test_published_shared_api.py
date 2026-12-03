import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class PublishedSharedApiTests(unittest.TestCase):
    def test_views14_profile_uses_immutable_release_and_complete_modules(self):
        path = ROOT / 'tests/native-packages/shared-api-0.1.4.json'
        self.assertTrue(path.is_file(), 'The released Views14 cohort needs an independent immutable profile.')
        profile = json.loads(path.read_text())
        self.assertEqual(profile['source_commit'], '7fa387551e86f0c7a4a6b1c8224fadbcbb7cf517')
        self.assertEqual(profile['shared_assertions'], {'native': 1628, 'browser': 1641})
        self.assertEqual(profile['native_lifetime_assertions'], 54)
        self.assertEqual(profile['browser_context_assertions'], 10)
        for target in ['native', 'browser']:
            for group, count in {'C11': 82, 'C12': 50, 'C14': 99, 'C19': 64, 'C21': 44, 'D12': 109}.items():
                self.assertEqual(profile['module_assertions'][target][group], count)

    def test_views15_profile_uses_immutable_release_and_complete_modules(self):
        path = ROOT / 'tests/native-packages/shared-api-0.1.5.json'
        self.assertTrue(path.is_file(), 'The released Views15 cohort needs an independent immutable profile.')
        profile = json.loads(path.read_text())
        self.assertEqual(profile['source_commit'], '65c0711c03c73fde809462db4571e529f881b183')
        self.assertEqual((profile['view_version'], profile['backend_version'], profile['dom_version'],
                          profile['native_version'], profile['native_abi']),
                         ('0.1.5', '0.1.0-alpha.5', '0.1.0-alpha.15', '0.1.0-preview.15', 23))
        self.assertEqual(profile['shared_assertions'], {'native': 1755, 'browser': 1768})
        self.assertEqual(profile['native_lifetime_assertions'], 87)
        self.assertEqual(profile['browser_context_assertions'], 13)
        previous = json.loads((ROOT / 'tests/native-packages/shared-api-0.1.4.json').read_text())
        for target in ['native', 'browser']:
            self.assertEqual(profile['module_assertions'][target]['C13'], 127)
            self.assertEqual(set(profile['module_assertions'][target]),
                             set(previous['module_assertions'][target]) | {'C13'})

    def test_views16_profile_uses_immutable_release_and_complete_modules(self):
        profile = json.loads((ROOT / 'tests/native-packages/shared-api-0.1.6.json').read_text())
        self.assertEqual(profile['source_commit'], 'fdb46f000bc5d3ad8471e6734fca11efdf9d7e19')
        self.assertEqual((profile['view_version'], profile['backend_version'], profile['dom_version'],
                          profile['native_version'], profile['native_abi']),
                         ('0.1.6', '0.1.0-alpha.6', '0.1.0-alpha.16', '0.1.0-preview.16', 24))
        self.assertEqual(profile['shared_assertions'], {'native': 2642, 'browser': 2655})
        self.assertEqual(profile['native_lifetime_assertions'], 136)
        self.assertEqual(profile['browser_context_assertions'], 19)
        previous = json.loads((ROOT / 'tests/native-packages/shared-api-0.1.5.json').read_text())
        for target in ['native', 'browser']:
            self.assertEqual((profile['module_assertions'][target]['G07'], profile['module_assertions'][target]['G08']), (177, 710))
            self.assertEqual(set(profile['module_assertions'][target]),
                             set(previous['module_assertions'][target]) | {'G07', 'G08'})

    def test_views17_profile_uses_immutable_release_and_complete_modules(self):
        profile = json.loads((ROOT / 'tests/native-packages/shared-api-0.1.7.json').read_text())
        self.assertEqual(profile['source_commit'], '3ed59e373e189d9f12ee3bfa74b97d01c6063863')
        self.assertEqual((profile['view_version'], profile['backend_version'], profile['dom_version'],
                          profile['native_version'], profile['native_abi']),
                         ('0.1.7', '0.1.0-alpha.7', '0.1.0-alpha.17', '0.1.0-preview.17', 25))
        self.assertEqual(profile['shared_assertions'], {'native': 3113, 'browser': 3126})
        self.assertEqual(profile['native_lifetime_assertions'], 183)
        self.assertEqual(profile['browser_context_assertions'], 22)
        previous = json.loads((ROOT / 'tests/native-packages/shared-api-0.1.6.json').read_text())
        for target in ['native', 'browser']:
            self.assertEqual(profile['module_assertions'][target]['C16'], 471)
            self.assertEqual(set(profile['module_assertions'][target]),
                             set(previous['module_assertions'][target]) | {'C16'})

    def test_views18_profile_uses_immutable_release_and_complete_modules(self):
        profile = json.loads((ROOT / 'tests/native-packages/shared-api-0.1.8.json').read_text())
        self.assertEqual(profile['source_commit'], 'd343d46cff3ba371062a3561383c0257148ea68e')
        self.assertEqual((profile['view_version'], profile['backend_version'], profile['dom_version'],
                          profile['native_version'], profile['native_abi']),
                         ('0.1.8', '0.1.0-alpha.8', '0.1.0-alpha.18', '0.1.0-preview.17', 25))
        self.assertEqual(profile['shared_assertions'], {'native': 3293, 'browser': 3306})
        self.assertEqual(profile['native_lifetime_assertions'], 183)
        self.assertEqual(profile['browser_context_assertions'], 22)
        previous = json.loads((ROOT / 'tests/native-packages/shared-api-0.1.7.json').read_text())
        for target in ['native', 'browser']:
            for module, count in {'H02': 180}.items():
                self.assertEqual(profile['module_assertions'][target][module], count)
            self.assertEqual(set(profile['module_assertions'][target]),
                             set(previous['module_assertions'][target]) | {'H02'})


if __name__ == '__main__':
    unittest.main()
