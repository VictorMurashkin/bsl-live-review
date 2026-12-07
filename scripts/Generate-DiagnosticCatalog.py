"""Generate the embedded rule catalog from the source bundle shipped with BSL Live Review."""
import argparse
from io import BytesIO
import json
from pathlib import Path
import re
from zipfile import ZipFile


def generate(bundle_path):
    with ZipFile(bundle_path) as bundle:
        with ZipFile(BytesIO(bundle.read("bsl-language-server-1.0.7-preview.1-source.zip"))) as source:
            files = {name.rsplit("/", 1)[-1]: name for name in source.namelist()}
            definitions = json.loads(source.read(files["parameters-schema.json"]))["definitions"]
            rules = {}
            for code, definition in sorted(definitions.items()):
                implementation = source.read(files[f"{code}Diagnostic.java"]).decode("utf-8")
                metadata = implementation.split("@DiagnosticMetadata(", 1)[1].split("\n)", 1)[0]
                localization = source.read(files[f"{code}Diagnostic_ru.properties"]).decode("utf-8")
                labels = dict(line.split("=", 1) for line in localization.splitlines()
                              if not line.startswith(("#", "!")) and "=" in line)
                rules[code] = {
                    "Name": labels.get("diagnosticName", definition["title"]),
                    "Enabled": definition["default"],
                    "Tags": sorted(set(re.findall(r"DiagnosticTag\.([A-Z]+)", metadata))),
                    "Parameters": {
                        name: {"Kind": parameter["type"], "Default": parameter["default"],
                               "Label": labels.get(name, parameter["title"])}
                        for name, parameter in sorted(definition.get("properties", {}).items())
                    },
                }
            return rules


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source_bundle", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    rules = generate(args.source_bundle)
    args.output.write_text(json.dumps(rules, ensure_ascii=False, separators=(",", ":")) + "\n",
                           encoding="utf-8", newline="\n")
    print(f"Generated {len(rules)} diagnostics.")
