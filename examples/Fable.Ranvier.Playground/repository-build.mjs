import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const cwd = fileURLToPath(new URL('../../', import.meta.url));
const args = process.argv.slice(2);
const options = { cwd, stdio: 'inherit' };
let child;
if (process.platform === 'win32') {
  child = spawnSync('py', ['-3', 'Build/bootstrap.py', ...args], options);
  if (child.error?.code === 'ENOENT') {
    child = spawnSync('python', ['Build/bootstrap.py', ...args], options);
  }
} else {
  child = spawnSync('./build.sh', args, options);
}
if (child.error) console.error(child.error.message);
process.exitCode = child.status ?? 1;
