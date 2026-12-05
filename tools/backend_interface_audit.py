import os, re

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"
IFACE = os.path.join(ROOT, "src", "WhatsApp.Protocol", "Abstractions", "IWhatsAppBackend.cs")
STORE = os.path.join(ROOT, "src", "WhatsApp.Storage.Sqlite", "SqliteHistoryStore.cs")


def read(p):
    with open(p, encoding="utf-8", errors="replace") as h:
        return h.read()


src = read(IFACE)
# split into interfaces
parts = re.split(r"public\s+interface\s+(\w+)", src)
print("=== IWhatsAppBackend interfaces ===")
total = 0
for i in range(1, len(parts), 2):
    name, body = parts[i], parts[i + 1]
    sigs = re.findall(r"ValueTask<?[^;]*?\s(\w+)\s*\(", body)
    print(f"  {name:34s} {len(sigs):3d} methods")
    total += len(sigs)
print(f"  TOTAL {total} interface methods")

# Now check each is implemented in Storage
impl_files = []
for dp, dn, fns in os.walk(os.path.join(ROOT, "src", "WhatsApp.Storage.Sqlite")):
    if r"\bin" in dp or r"\obj" in dp:
        continue
    for fn in fns:
        if fn.endswith(".cs"):
            impl_files.append(os.path.join(dp, fn))
impl_blob = "\n".join(read(f) for f in impl_files)

print("\n=== interface methods NOT found in Storage.Sqlite ===")
missing = []
for i in range(1, len(parts), 2):
    name, body = parts[i], parts[i + 1]
    for m in re.findall(r"ValueTask<?[^;]*?\s(\w+)\s*\(", body):
        if not re.search(r"\b" + re.escape(m) + r"\s*\(", impl_blob):
            missing.append((name, m))
if missing:
    for n, m in missing:
        print(f"  {n}.{m}")
else:
    print("  (none - all implemented)")

# Also: methods implemented but declared with different names? count impl
print(f"\nStorage.Sqlite files: {len(impl_files)}")
