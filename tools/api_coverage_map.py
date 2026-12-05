import os, re, collections

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"

def cs(base):
    out = []
    for dp, dn, fns in os.walk(base):
        if r"\bin" in dp or r"\obj" in dp:
            continue
        for fn in fns:
            if fn.endswith(".cs"):
                out.append(os.path.join(dp, fn))
    return out

def read(p):
    with open(p, encoding="utf-8", errors="replace") as h:
        return h.read()

def loc(p):
    return read(p).count("\n") + 1

# --- Api source files ---
api = cs(os.path.join(ROOT, "src", "WhatsApp.Api"))
print(f"WhatsApp.Api: {len(api)} files, {sum(loc(f) for f in api):,} lines\n")

# --- test files ---
tests = cs(os.path.join(ROOT, "tests"))
test_blob = "\n".join(read(f) for f in tests)
print(f"tests/: {len(tests)} files, {sum(loc(f) for f in tests):,} lines\n")

# --- attribute tests to Api source files by class-name mention ---
print("=== Which Api types appear in ANY test file? ===")
decl = re.compile(r"^\s*(?:public\s+|internal\s+)?(?:sealed\s+|abstract\s+|static\s+|partial\s+|readonly\s+|unsafe\s+)*"
                  r"(?:class|record|interface|enum|struct)\s+([A-Za-z_][A-Za-z0-9_]*)", re.M)

rows = []
for f in api:
    src = read(f)
    names = decl.findall(src)
    primary = names[0] if names else os.path.basename(f)[:-3]
    mentioned = [n for n in names if re.search(r"\b" + re.escape(n) + r"\b", test_blob)]
    rows.append((primary, os.path.basename(f), loc(f), len(names), mentioned))

rows.sort(key=lambda r: -r[2])
covered = [r for r in rows if r[4]]
uncovered = [r for r in rows if not r[4]]

print(f"  Api files with >=1 type named in tests : {len(covered)}/{len(rows)}")
print(f"  Api files with NO type named in tests  : {len(uncovered)}/{len(rows)}")
print(f"  lines in files with no test mention    : {sum(r[2] for r in uncovered):,}")
print()

print("=== UNCOVERED Api files (largest first) ===")
for primary, fn, n, ntypes, _ in uncovered:
    print(f"  {n:>5} lines  {fn:42s} [{ntypes} types]")

print()
print("=== COVERED Api files (largest first) ===")
for primary, fn, n, ntypes, men in covered[:22]:
    print(f"  {n:>5} lines  {fn:42s} covered: {','.join(men[:4])}")
