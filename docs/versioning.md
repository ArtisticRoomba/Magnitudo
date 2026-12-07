# Versioning and releasing

Magnitudo uses Semantic Versioning 2.0.0. `Magnitudo` and `Magnitudo.Analyzers` always have the same version, and
`Version.props` stores it.

## Change the version

Do not change `Version.props` with a text editor, or else `Version`, `AssemblyVersion`, and `FileVersion` can become
different. `eng/version.py` keeps them the same. Each command that writes a version also updates the `PackageReference`
versions in `docs/install.md`. If that file has no `Magnitudo` or `Magnitudo.Analyzers` reference, the command stops
with an error before it writes anything:

```shell
python3 eng/version.py get
python3 eng/version.py set 0.3.0-beta.1
python3 eng/version.py bump patch --prerelease rc.1
python3 eng/version.py bump prerelease     # 0.2.0-alpha.1 -> 0.2.0-alpha.2
python3 eng/version.py promote             # 0.2.0-rc.2 -> 0.2.0
```

`bump major|minor|patch` resets the lower components. It removes the prerelease unless you give `--prerelease`.
`bump prerelease` adds 1 to the last numeric prerelease identifier. It stops with an error on a version without a
prerelease.

## Release notes

`RELEASE-NOTES.md` gives the changes in each version, with the newest version first. Add an entry below `## Master` in
the same PR as the change. Master always has five subsections in this order, and an empty subsection contains
`*None yet*`:

- Breaking changes: changes that cause build errors in code that uses Magnitudo, or that change how that code operates.
- New features: new catalog options, diagnostics, or target frameworks.
- Bugfixes: corrections of incorrect operation.
- Other: documentation and other changes that users can see.
- Internal: tests, tooling, and refactors that users do not see.

`set`, `bump`, and `promote` also do the rollover of the notes. The command moves the Master entries into a new
`## <version>` section immediately below Master. It removes the empty subsections from that section and resets Master
to the empty template. The rollover writes at the same time as the version files, so incorrect notes stop the command
before it changes anything. The notes are incorrect when Master is missing, when Master has an unknown subsection
heading, or when the version has a section.

To print the notes of one version, give the version. To print the notes of Master, give no version:

```shell
python3 eng/version.py notes 0.2.0-alpha.1
python3 eng/version.py notes
```

## Release

Commit the version change. Then tag the commit. Then push the tag:

```shell
python3 eng/version.py verify
python3 eng/version.py tag
git push origin v0.2.0-alpha.1
```

`verify` makes sure that the assembly and file versions agree and that `docs/install.md` gives the same version. It
also makes sure that `RELEASE-NOTES.md` has a section for the version, that the tree is clean, and that `HEAD` contains
the version. Entries below Master do not cause a `verify` failure. `tag` runs `verify` and makes an annotated
`vX.Y.Z[-prerelease]` tag locally. The two commands do not push, so the push is always your own step.

A pushed `v*` tag runs `.github/workflows/publish.yml`. The workflow compares the tag with `Version.props`. It builds
the code, runs the tests, and makes the packages. Then it makes sure that the two packages have the tagged version. A
different job in the `nuget-release` environment pushes the packages to nuget.org.
