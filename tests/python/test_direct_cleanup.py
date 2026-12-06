import json
import os
import pathlib
import re
import tempfile
import textwrap
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]


@unittest.skipUnless(os.name == 'posix', 'requires local Linux container')
class DirectCleanupTests(unittest.TestCase):
    def execute(self, conflicting):
        source = (ROOT / 'gui/V8Ci.Gui/Servers/ServerDirectCleanup.cs').read_text(encoding='utf-8')
        script = textwrap.dedent(re.search(r'private const string Install = """\n(.*?)\n""";', source, re.S)[1])
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder)
            services = root / 'services'
            services.mkdir()
            (root / 'locks').mkdir()
            unit = 'v8-ci-direct-clean-' + 'a' * 16
            helper = services / (unit + '.py')
            other = services / ('v8-ci-direct-clean-' + 'b' * 16 + '.py')
            helper_text = 'ROOT=' + json.dumps(str(root / 'direct')) + '\nBINARY="/usr/local/bin/v8-ci"\nDAYS=1\n'
            helper.write_text(helper_text)
            p = dict(unit=unit, scriptPath=str(helper), script=helper_text, service='service', timer='timer', root=str(root / 'direct'))
            for extension in ['service', 'timer']:
                (services / (unit + '.' + extension)).write_text(extension)
            if conflicting:
                other.write_text(helper_text)
            inode = helper.stat().st_ino
            script = script.replace('/etc/systemd/system', str(services)).replace('/run/lock', str(root / 'locks')).replace('/etc/v8-ci', str(services))
            # Preserve recognition of the production path in the command parser.
            script = script.replace("r'" + str(services), "r'" + re.escape(str(services)))
            split = script.index("with open('/run/lock".replace('/run/lock', str(root / 'locks')))
            namespace = dict(p=p)
            exec(script[:split], namespace)
            calls = []
            def checked(*args):
                calls.append(args)
                if 'list-unit-files' in args:
                    return 'renamed.timer enabled enabled' if conflicting else ''
                if '--property=Triggers' in args:
                    return 'renamed.service'
                if 'cat' in args:
                    return 'ExecStart=/usr/bin/python3 ' + str(other)
                return 'active'
            namespace['checked'] = checked
            if conflicting:
                with self.assertRaisesRegex(RuntimeError, 'Conflicting direct cleanup'):
                    exec(script[split:], namespace)
            else:
                with self.assertRaises(SystemExit) as result:
                    exec(script[split:], namespace)
                self.assertEqual(0, result.exception.code)
            self.assertEqual(inode, helper.stat().st_ino)
            self.assertFalse(any('enable' in call or 'daemon-reload' in call for call in calls))

    def test_existing_identical_files_are_not_replaced(self):
        self.execute(False)

    def test_renamed_timer_with_same_scope_blocks_duplicate(self):
        self.execute(True)
