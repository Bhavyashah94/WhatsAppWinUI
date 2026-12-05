import os, json, collections

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"
SRC = os.path.join(ROOT, "src")

def loc(p):
    with open(p, encoding="utf-8", errors="replace") as h:
        return h.read().count("\n") + 1

files = []
for proj in ("WhatsApp.Api", "WhatsApp.Protocol", "WhatsApp.Storage.Sqlite",
             "WhatsApp.Transport", "WhatsApp.Calling", "WhatsApp.WaProto"):
    base = os.path.join(SRC, proj)
    if not os.path.isdir(base):
        continue
    for dp, dn, fns in os.walk(base):
        if r"\bin" in dp or r"\obj" in dp:
            continue
        for fn in fns:
            if not fn.endswith(".cs"):
                continue
            p = os.path.join(dp, fn)
            rel = os.path.relpath(p, ROOT)
            files.append({"proj": proj, "path": rel, "abs": p, "loc": loc(p)})

files.sort(key=lambda f: (f["proj"], -f["loc"]))

print(f"=== {len(files)} source files, {sum(f['loc'] for f in files):,} LOC ===\n")
for proj in ("WhatsApp.Api", "WhatsApp.Protocol", "WhatsApp.Storage.Sqlite",
             "WhatsApp.Transport", "WhatsApp.Calling", "WhatsApp.WaProto"):
    sub = [f for f in files if f["proj"] == proj]
    if not sub:
        continue
    print(f"{proj}: {len(sub)} files, {sum(f['loc'] for f in sub):,} LOC")
    for f in sub:
        print(f"   {f['loc']:>5}  {os.path.basename(f['path'])}")

with open(os.path.join(ROOT, "tools", "src_inventory.json"), "w", encoding="utf-8") as h:
    json.dump(files, h, indent=1)
print("\nwrote tools/src_inventory.json")
