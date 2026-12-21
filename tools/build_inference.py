#!/usr/bin/env python3
"""Prepare the offline CPU sources, notices and graph plans before CMake."""
import argparse
import hashlib
import json
import shutil
import tarfile
import tempfile
from pathlib import Path, PurePosixPath
from compile_models import compile_plan
from package import ROOT, MODELS, checked, fetch

LOCK = ROOT / 'licenses/inference-sources.json'
NOTICE = ROOT / 'licenses/Runtime-Notices.txt'


def extract(archive, destination, revision):
    # Only regular sources are needed. In particular XNNPACK's optional
    # generator symlink does not need to be created on Windows.
    with tarfile.open(archive, 'r:gz') as tar:
        for member in tar:
            if not member.isfile():
                continue
            path = PurePosixPath(member.name)
            if (len(path.parts) < 2 or not path.parts[0].endswith('-'+revision)
                    or '..' in path.parts or '\\' in member.name or ':' in member.name):
                raise ValueError('Unexpected archive member ' + member.name)
            target = destination.joinpath(*path.parts[1:])
            target.parent.mkdir(parents=True, exist_ok=True)
            with tar.extractfile(member) as source, target.open('xb') as output:
                shutil.copyfileobj(source, output)


def notices(sources, deps):
    records = ['Farmer FaceCam / CPU inference sources',
               'The mod links XNNPACK statically. The build uses the following pinned',
               'source archives and includes notices for the accompanying headers and',
               'support libraries. The upstream source files are unmodified.', '']
    for name, item in deps.items():
        repo, rev = item['repository'], item['commit']
        records += [name, 'https://github.com/'+repo+'/tree/'+rev,
                    'Source archive SHA-256   '+item['sha256'], '']
        for rel in (['LICENSE','deps/clog/LICENSE'] if name=='cpuinfo' else ['LICENSE']):
            data = (sources/name/rel).read_bytes()
            records += [name+'/'+rel+'   SHA-256 '+hashlib.sha256(data).hexdigest(),
                        data.decode('utf-8').rstrip(), '']
    return ('\n'.join(records)+'\n').encode()


def prepare(cache, work, offline):
    deps = json.loads(LOCK.read_bytes())
    cache.mkdir(parents=True, exist_ok=True)
    work.mkdir(parents=True, exist_ok=True)
    plans = [compile_plan(cache / name, key)
             for name, key in zip(MODELS[:3], ('detectorPlan','meshPlan','segmentPlan'))]
    # A fresh source directory prevents stale headers or edited kernel files
    # from entering the build. Old files must never be deleted outside work.
    with tempfile.TemporaryDirectory(dir=work) as temp:
        tree = Path(temp) / 'src'
        for name, item in deps.items():
            repo, rev, digest = item['repository'], item['commit'], item['sha256']
            archive = cache / (name+'-'+rev+'.tar.gz')
            if offline:
                checked(archive, digest)
            else:
                fetch(archive, digest, 'https://codeload.github.com/'+repo+'/tar.gz/'+rev)
            extract(archive, tree/name, rev)
        if notices(tree, deps) != NOTICE.read_bytes():
            raise ValueError('Source licenses changed. Review the runtime notices before building.')
        target = work / 'src'
        if target.exists():
            if target.is_symlink() or not (work/'.facecam-engine').is_file():
                raise ValueError('Choose a dedicated, empty engine work directory')
            target.rename(Path(temp)/'previous')
        tree.rename(target)
        (work/'.facecam-engine').write_bytes(b'Generated FaceCam dependency sources\n')
    (work/'plans.inc').write_bytes(('\n'.join(plans)+'\n').encode())
    print('Verified six source archives, seven license texts and three model graphs')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('cache', type=Path)
    parser.add_argument('work', type=Path)
    parser.add_argument('--offline', action='store_true')
    opts = parser.parse_args()
    prepare(opts.cache, opts.work, opts.offline)
