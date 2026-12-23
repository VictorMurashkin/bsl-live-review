import argparse
import csv
import hashlib
import io
import subprocess
import tempfile
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


SERVER_SHA = "9f62765edd344d66456da24c906eaf623a03c56e90e5aafee466200100909f64"
SOURCE_SET_SHA = "8d11e5e76c1cdf6ec717b35611a37a661833a490ca302761436d2abb1f1e5a05"
APPLICATION_SHA = "3aad8a232804da3966c45f4290551b0e8c7f6b8d2c4866526287a8c888947ec7"
APPLICATION_NAME = "bsl-language-server-1.0.7-exec.jar"
LAYOUT_NAME = "bsl-language-server-1.0.7-spring-layout.zip"
XMLPULL_SOURCE = "sources/xmlpull-1.2.0-source.zip"
XMLPULL_OLD = "xmlpull-1.1.3.1.jar"
XMLPULL_NEW = "xmlpull-1.2.0.jar"
ENGLISH_JAR = "language-en-6.8.jar"
ENGLISH_MODEL = "org/languagetool/resource/en/spelling_correction_model.bin"
EXCLUDED_MODELS = ("opennlp-chunk-models-1.5.jar", "opennlp-postag-models-1.5.jar",
                   "opennlp-tokenize-models-1.5.jar")
MANIFEST = "META-INF/MANIFEST.MF"


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def require_sha256(path, expected):
    if sha256(path) != expected.casefold():
        raise ValueError(f"SHA-256 differs for {path.name}")


def update_manifest(data):
    lines = data.replace(b"\r\n ", b"").split(b"\r\n")
    matches = [line for line in lines if line.startswith(b"Class-Path:")]
    old_library = f"lib/{XMLPULL_OLD}".encode("ascii")
    new_library = f"lib/{XMLPULL_NEW}".encode("ascii")
    if len(matches) != 1 or matches[0].count(old_library) != 1:
        raise ValueError("Expected one class path entry for the original XMLPull JAR")
    line = matches[0].replace(old_library, new_library)
    for model in EXCLUDED_MODELS:
        token = b" lib/" + model.encode("ascii")
        if line.count(token) != 1:
            raise ValueError(f"Unexpected class path for {model}")
        line = line.replace(token, b"")
    folded = [line[:70]]
    folded.extend(b" " + line[i:i + 69] for i in range(70, len(line), 69))
    lines[lines.index(matches[0])] = b"\r\n".join(folded)
    return b"\r\n".join(lines)


def build_xmlpull(source_set, stage, jdk):
    source_root = stage / "xmlpull-source"
    with ZipFile(io.BytesIO(source_set.read(XMLPULL_SOURCE))) as archive:
        archive.extractall(source_root)
    module = source_root / "xmlpull-1.2.0" / "xmlpull"
    sources = sorted((module / "src" / "main" / "java").rglob("*.java"))
    if not sources:
        raise ValueError("No Java source files in the XMLPull module")
    classes = stage / "xmlpull-classes"
    licenses = classes / "META-INF"
    licenses.mkdir(parents=True)
    subprocess.run(
        [jdk / "javac.exe", "--release", "9", "-encoding", "UTF-8", "-d", classes, *sources],
        check=True,
    )
    (licenses / "LICENSE.txt").write_bytes((module / "LICENSE.txt").read_bytes())
    manifest = stage / "xmlpull-manifest.mf"
    manifest.write_bytes(
        b"Manifest-Version: 1.0\r\nImplementation-Version: 1.2.0\r\n"
        b"Implementation-Title: XMLPull API\r\n\r\n"
    )
    jar = stage / XMLPULL_NEW
    subprocess.run(
        [jdk / "jar.exe", "--create", "--file", jar, "--manifest", manifest,
         "--date=2019-12-11T00:00:00Z", "-C", classes, "."],
        check=True,
    )
    return jar


POOL = "com/github/_1c_syntax/bsl/languageserver/diagnostics/typo/JLanguageToolPool"


PARSE_ERROR = "com/github/_1c_syntax/bsl/languageserver/diagnostics/ParseErrorDiagnostic"


def compile_overrides(source_set, stage, spring, server, jdk):
    with ZipFile(io.BytesIO(source_set.read("bsl-language-server-1.0.7-source.zip"))) as archive:
        parser = stage / "ParseErrorDiagnostic.java"
        parser.write_bytes(archive.read("bsl-language-server-1.0.7/src/main/java/" + PARSE_ERROR + ".java"))
        source = stage / "JLanguageToolPool.java"
        source.write_bytes(archive.read("bsl-language-server-1.0.7/src/main/java/" + POOL + ".java"))
    subprocess.run([jdk / "javac.exe", "--release", "21", "-proc:none", "-encoding", "UTF-8",
                    "-classpath", str(spring / server.name) + ";" + str(spring / "lib" / "*"),
                    "-d", stage, source, parser], check=True)
    return {name + ".class": (stage / (name + ".class")).read_bytes() for name in (POOL, PARSE_ERROR)}


def prepare(server, source, jdk, output):
    if output.exists():
        raise FileExistsError(output)
    require_sha256(server, SERVER_SHA)
    require_sha256(source, SOURCE_SET_SHA)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="bsl-layout-", dir=output.parent) as temporary:
        stage = Path(temporary)
        spring = stage / "spring"
        subprocess.run(
            [jdk / "java.exe", "-Djarmode=tools", "-jar", server,
             "extract", "--destination", spring],
            check=True,
        )
        with ZipFile(source) as source_set:
            rows = list(csv.DictReader(io.StringIO(source_set.read("LIBRARIES.csv").decode("utf-8-sig"))))
            catalog = {row["JAR"]: row["SHA256"] for row in rows}
            overrides = compile_overrides(source_set, stage, spring, server, jdk)
            xmlpull = build_xmlpull(source_set, stage, jdk)

        application = stage / APPLICATION_NAME
        with ZipFile(spring / server.name) as original, ZipFile(application, "w") as patched:
            for entry in original.infolist():
                data = overrides[entry.filename] if entry.filename in overrides else original.read(entry)
                patched.writestr(entry, update_manifest(data) if entry.filename == MANIFEST else data)
        require_sha256(application, APPLICATION_SHA)

        libraries = {path.name: path for path in (spring / "lib").glob("*.jar")}
        if XMLPULL_OLD not in libraries or XMLPULL_NEW in libraries:
            raise ValueError("Unexpected XMLPull version in the extracted Spring Boot layout")
        for model in EXCLUDED_MODELS:
            del libraries[model]
        del libraries[XMLPULL_OLD]
        libraries[XMLPULL_NEW] = xmlpull
        if len(rows) != 203 or len(catalog) != len(rows) or libraries.keys() != catalog.keys():
            raise ValueError("Extracted library names do not match the release catalog")
        english = stage / ENGLISH_JAR
        with ZipFile(libraries[ENGLISH_JAR]) as original, ZipFile(english, "w") as patched:
            if original.namelist().count(ENGLISH_MODEL) != 1:
                raise ValueError("Expected one LanguageTool ranking model in the original JAR")
            for entry in original.infolist():
                if entry.filename != ENGLISH_MODEL:
                    patched.writestr(entry, original.read(entry))
        libraries[ENGLISH_JAR] = english
        for name, path in libraries.items():
            require_sha256(path, catalog[name])

        package = stage / LAYOUT_NAME
        with ZipFile(package, "w") as archive:
            entries = [(APPLICATION_NAME, application)]
            entries.extend((f"lib/{name}", libraries[name]) for name in sorted(libraries))
            for name, path in entries:
                archive.writestr(ZipInfo(name), path.read_bytes(), ZIP_DEFLATED, compresslevel=1)
        package.rename(output)
    return len(libraries)


def main():
    parser = argparse.ArgumentParser(description="Prepare the BSL Live Review Spring Boot layout.")
    parser.add_argument("--server-jar", type=Path, required=True)
    parser.add_argument("--source-set", type=Path, required=True)
    parser.add_argument("--jdk-bin", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        count = prepare(args.server_jar.resolve(), args.source_set.resolve(), args.jdk_bin.resolve(),
                        args.output.resolve())
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"{error}\n")
    print(f"Verified {count} libraries. Wrote {args.output}.")


if __name__ == "__main__":
    main()
