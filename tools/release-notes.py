"""Validate release metadata and print the matching changelog section."""
import argparse
import pathlib
import re
import tomllib


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('tag')
    args = parser.parse_args()
    version = args.tag.removeprefix('v')
    package_version = tomllib.loads(pathlib.Path('Cargo.toml').read_text(encoding='utf-8'))['package']['version']
    if version != package_version:
        parser.exit(1, f'Tag {args.tag} does not match Cargo.toml version {package_version}.\n')
    changelog = pathlib.Path('CHANGELOG.md').read_text(encoding='utf-8')
    heading = re.search(r'^## \[' + re.escape(version) + r'\] - [^\n]+$', changelog, re.M)
    if heading is None:
        parser.exit(1, f'CHANGELOG.md has no release notes for {version}. Commit them before creating the tag.\n')
    notes = re.split(r'^## \[', changelog[heading.end():], maxsplit=1, flags=re.M)[0].strip()
    if not notes:
        parser.exit(1, f'CHANGELOG.md release notes for {version} are empty.\n')
    print(notes)


if __name__ == '__main__':
    main()
