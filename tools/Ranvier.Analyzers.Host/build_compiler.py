import argparse
import concurrent.futures
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import signal
import subprocess
import time
import urllib.request


ROOT = Path(__file__).resolve().parent
SDK = '10.0.403'
# SHA-256 of each source file after compiler.patch: Exprs.fs carries the expression-conversion guard,
# Caches.fs/Caches.fsi carry the dotnet/fsharp#20758 port that removes the Cache finalizer.
PATCHED_SOURCES = {
    'src/Compiler/Symbols/Exprs.fs': 'fdd4a841175a87f2ec4ea4e849a79f333f97fb155af1e76ecde7a9229fe407f2',
    'src/Compiler/Utilities/Caches.fs': '5194d70d7b535e94c38c981d4fe8416d707f7f8886c64ec1816502f38635308e',
    'src/Compiler/Utilities/Caches.fsi': '33cc2a99a3fcb2f8ed5b19dc88f4334d86a72615ea95d73798affbe5b4657a78',
}
HUNK_HEADER = re.compile(r'@@ -\d+(?:,(\d+))? \+\d+(?:,(\d+))? @@\n')


def sha256(content):
    return hashlib.sha256(content).hexdigest()


def git_blob(content):
    return hashlib.sha1(b'blob ' + str(len(content)).encode() + b'\0' + content).hexdigest()


def destination(root, name):
    relative = PurePosixPath(name)
    if relative.is_absolute() or '..' in relative.parts or '\\' in name or ':' in name:
        raise ValueError(f'Invalid pinned source path: {name}')
    target = (root / name).resolve()
    if not target.is_relative_to(root.resolve()):
        raise ValueError(f'Source path escapes its directory: {name}')
    return target


def fetch_source(source, manifest):
    def fetch(item):
        name, expected = item
        target = destination(source, name)
        if target.is_file():
            content = target.read_bytes()
            if git_blob(content) == expected or sha256(content) == PATCHED_SOURCES.get(name):
                return
            raise ValueError(f'Existing source differs from its pin: {name}')
        url = f'https://raw.githubusercontent.com/dotnet/dotnet/{manifest["pin"]}/src/fsharp/{name}'
        request = urllib.request.Request(url, headers={'User-Agent': 'Ranvier.Analyzers.Host source producer'})
        with urllib.request.urlopen(request, timeout=60) as response:
            content = response.read(32 * 1024 * 1024 + 1)
        if git_blob(content) != expected:
            raise ValueError(f'Downloaded source differs from its Git blob: {name}')
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(content)

    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(fetch, manifest['gitBlobs'].items()))


def parse_patch(patch):
    """Maps each path in a unified diff to its hunks, as (original, patched) byte pairs in file order."""
    lines = patch.decode().splitlines(keepends=True)
    files = {}
    hunks = None
    index = 0
    while index < len(lines):
        line = lines[index]
        if line.startswith('--- a/'):
            name = line[len('--- a/'):].rstrip('\n')
            if index + 1 == len(lines) or lines[index + 1] != f'+++ b/{name}\n' or name in files:
                raise ValueError(f'Unexpected compiler patch file header at line {index + 1}.')
            hunks = files[name] = []
            index += 2
            continue
        header = HUNK_HEADER.fullmatch(line)
        if hunks is None or not header:
            raise ValueError(f'Unexpected compiler patch line {index + 1}.')
        old_count, new_count = (int(count or 1) for count in header.groups())
        old, new = [], []
        index += 1
        while len(old) < old_count or len(new) < new_count:
            if index == len(lines) or lines[index][:1] not in (' ', '-', '+'):
                raise ValueError(f'Truncated compiler patch hunk at line {index + 1}.')
            tag, text = lines[index][0], lines[index][1:]
            if tag != '+':
                old.append(text)
            if tag != '-':
                new.append(text)
            index += 1
        if len(old) != old_count or len(new) != new_count:
            raise ValueError(f'Compiler patch hunk ending at line {index} differs from its header counts.')
        hunks.append((''.join(old).encode(), ''.join(new).encode()))
    return files


def apply_patch(source, spec, manifest):
    patch = (ROOT / 'compiler.patch').read_bytes()
    if sha256(patch) != spec['sourceGuardSha256']:
        raise ValueError('Compiler patch differs from its reviewed pin.')
    files = parse_patch(patch)
    if set(files) != set(PATCHED_SOURCES):
        raise ValueError('Compiler patch files differ from the reviewed patched sources.')
    for name, hunks in files.items():
        target = destination(source, name)
        content = target.read_bytes()
        if sha256(content) == PATCHED_SOURCES[name]:
            continue
        if git_blob(content) != manifest['gitBlobs'][name]:
            raise ValueError(f'Compiler source differs from its original Git blob: {name}')
        for old, new in hunks:
            if content.count(old) != 1:
                raise ValueError(f'Compiler patch context is not unique: {name}')
            content = content.replace(old, new, 1)
        if sha256(content) != PATCHED_SOURCES[name]:
            raise ValueError(f'Patched compiler source differs from its reviewed bytes: {name}')
        target.write_bytes(content)


def sdk_path(dotnet):
    output = subprocess.check_output([dotnet, '--list-sdks'], text=True)
    for line in output.splitlines():
        match = re.fullmatch(re.escape(SDK) + r' \[(.+)\]', line.strip())
        if match:
            return Path(match.group(1)) / SDK
    raise ValueError(f'The compiler producer requires .NET SDK {SDK}.')


def build(source, work, dotnet, spec):
    sdk = sdk_path(dotnet)
    restore_config = work / 'NuGet.Config'
    restore_config.write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<configuration><packageSources><clear/>'
        '<add key="official" value="https://api.nuget.org/v3/index.json" protocolVersion="3"/>'
        '</packageSources><packageSourceMapping><clear/>'
        '<packageSource key="official"><package pattern="*"/></packageSource>'
        '</packageSourceMapping></configuration>\n', encoding='utf-8')
    environment = dict(os.environ, MSBuildSDKsPath=str(sdk / 'Sdks'), DOTNET_HOST_PATH=dotnet,
                       DOTNET_CLI_USE_MSBUILD_SERVER='0', MSBUILDDISABLENODEREUSE='1',
                       DOTNET_GCHeapHardLimit='100000000', NUGET_PACKAGES=str(work / 'packages'),
                       NUGET_HTTP_CACHE_PATH=str(work / 'http-cache'))
    properties = ['Configuration=Release', 'BUILDING_USING_DOTNET=true', 'DISABLE_ARCADE=true',
                  'FSHARPCORE_USE_PACKAGE=true', 'FSharpCoreShippedPackageVersionValue=10.1.402',
                  'SKIP_NETCURRENT_FSC_BUILD=true', 'EnablePublishReadyToRun=false', 'IgnoreMibc=true',
                  'GenerateDocumentationFile=false', 'UseSharedCompilation=false',
                  'EnableSourceLink=false',
                  f'RestoreConfigFile={restore_config}',
                  f'SourceRevisionId={spec["compilerSourceCommit"]}',
                  'EnableXlfLocalization=false', 'UpdateXlfOnBuild=false']
    command = [dotnet, str(sdk / 'MSBuild.dll'), 'src/Compiler/FSharp.Compiler.Service.fsproj',
               '-restore', '-t:Build', '-m:1', '-nodeReuse:false', '-v:minimal',
               *['-p:' + value for value in properties]]
    started = time.monotonic()
    receipt = {'command': command, 'sdk': SDK, 'sourceCommit': spec['compilerSourceCommit'],
               'patchSha256': spec['sourceGuardSha256'], 'patchedSources': PATCHED_SOURCES,
               'restoreConfigSha256': sha256(restore_config.read_bytes()),
               'packageCache': str(work / 'packages')}
    process = None
    try:
        with (work / 'compiler-build.log').open('w', encoding='utf-8') as log:
            process = subprocess.Popen(command, cwd=source, env=environment, stdout=log, stderr=subprocess.STDOUT,
                                       start_new_session=os.name != 'nt',
                                       creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == 'nt' else 0)
            try:
                receipt['exit'] = process.wait(timeout=540)
            except BaseException:
                if os.name == 'nt':
                    try:
                        subprocess.run(['taskkill', '/PID', str(process.pid), '/T', '/F'],
                                       capture_output=True, check=True, timeout=10)
                    except (OSError, subprocess.SubprocessError) as error:
                        receipt['processTreeTerminationError'] = str(error)
                        if process.poll() is None:
                            process.kill()
                        process.wait(timeout=10)
                        raise RuntimeError('The compiler process-tree termination failed; descendant cleanup is unproven.') from error
                else:
                    try:
                        os.killpg(process.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
                process.wait(timeout=10)
                raise
        if receipt['exit'] != 0:
            raise RuntimeError(f'Compiler build failed; see {work / "compiler-build.log"}')
        compiler = source / 'artifacts/bin/FSharp.Compiler.Service/Release/netstandard2.0/FSharp.Compiler.Service.dll'
        receipt['compilerPath'] = str(compiler)
        receipt['compilerSha256'] = sha256(compiler.read_bytes())
        receipt['matchesReviewedCompiler'] = receipt['compilerSha256'] == spec['compilerSha256']
        if not receipt['matchesReviewedCompiler']:
            raise ValueError('Fresh compiler output differs from the reviewed DLL. Review the source-build receipt before changing the vendor pin; host packaging is blocked.')
        return compiler
    finally:
        receipt['seconds'] = round(time.monotonic() - started, 3)
        (work / 'compiler-build.json').write_text(json.dumps(receipt, indent=2) + '\n')


def main():
    parser = argparse.ArgumentParser(description='Build the pinned source-patched compiler without cloning the VMR or changing an SDK/tool cache.')
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--prepare-only', action='store_true')
    arguments = parser.parse_args()
    spec = json.loads((ROOT / 'vendor-spec.json').read_text())
    manifest = json.loads((ROOT / 'compiler-sources.json').read_text())
    if manifest['pin'] != spec['compilerSourceCommit'] or len(manifest['gitBlobs']) != 754 or manifest['sourceBytes'] != 24333291:
        raise ValueError('The bounded source manifest differs from the reviewed compiler source export.')
    work = arguments.work.resolve()
    source = work / 'source'
    source.mkdir(parents=True, exist_ok=True)
    fetch_source(source, manifest)
    apply_patch(source, spec, manifest)
    (work / 'compiler-source-receipt.json').write_text(json.dumps({
        'sourceCommit': manifest['pin'], 'sourceManifestSha256': sha256((ROOT / 'compiler-sources.json').read_bytes()),
        'files': len(manifest['gitBlobs']), 'sourceBytes': manifest['sourceBytes'],
        'patchSha256': spec['sourceGuardSha256'], 'patchedSources': PATCHED_SOURCES,
    }, indent=2) + '\n')
    if not arguments.prepare_only:
        dotnet = shutil.which(arguments.dotnet)
        if not dotnet:
            raise ValueError(f'Cannot locate dotnet: {arguments.dotnet}')
        print(build(source, work, dotnet, spec))


if __name__ == '__main__':
    main()
