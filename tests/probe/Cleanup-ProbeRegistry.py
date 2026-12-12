"""Final cleanup after the probe is no longer needed: deletes ONLY the registry keys that exist now but not in the pre-work snapshot,
leaving unrelated changes (Windows app-package keys) alone.
usage:  python Cleanup-ProbeRegistry.py <snapshot.reg> <fresh export.reg> <out.reg> [--list]
Run Remove-Probe.ps1 first (deletes the COM+ application and unregisters the DLLs), export HKLM\\SOFTWARE\\Classes again, then this script,
then `reg import <out.reg>`."""
import sys, re
def load(p):
    t = open(p, 'rb').read().decode('utf-16', 'ignore').replace('\r\n', '\n')
    d = {}; key = None
    for ln in t.split('\n'):
        if ln.startswith('['): key = ln.strip()[1:-1]; d[key] = []
    return d
snap = load(sys.argv[1]); now = load(sys.argv[2])
added = [k for k in now if k not in snap and 'AppModel' not in k]
# delete only the roots of the added subtrees (a [-key] removes its children)
roots = [k for k in added if not any(k != r and k.startswith(r + '\\') for r in added)]
print('added keys: %d, subtree roots to delete: %d' % (len(added), len(roots)))
if '--list' in sys.argv:
    for r in roots: print('  ' + r)
open(sys.argv[3], 'wb').write(('\r\n'.join(['Windows Registry Editor Version 5.00', ''] + ['[-%s]\r\n' % r for r in roots]) + '\r\n').encode('utf-16'))
