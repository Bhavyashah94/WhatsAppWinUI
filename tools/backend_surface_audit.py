import os, re, collections

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"


def cs_files(base, skip_bin=True):
    out = []
    for dirpath, dirnames, filenames in os.walk(base):
        if skip_bin and (r"\bin" in dirpath or r"\obj" in dirpath):
            continue
        for fn in filenames:
            if fn.endswith(".cs"):
                out.append(os.path.join(dirpath, fn))
    return out


def read(p):
    with open(p, encoding="utf-8", errors="replace") as h:
        return h.read()


def strip_comments(s):
    s = re.sub(r"/\*.*?\*/", " ", s, flags=re.S)
    s = re.sub(r"//[^\n]*", " ", s)
    return s


# ---- 1. public types declared in src ----
decl = re.compile(r"^\s*public\s+(?:sealed\s+|abstract\s+|static\s+|partial\s+|readonly\s+|unsafe\s+)*"
                  r"(?:class|record|interface|enum|struct)\s+([A-Za-z_][A-Za-z0-9_]*)", re.M)

src_types = {}
for proj in ("WhatsApp.Api", "WhatsApp.Protocol", "WhatsApp.Storage.Sqlite",
             "WhatsApp.Transport", "WhatsApp.Calling"):
    base = os.path.join(ROOT, "src", proj)
    names = set()
    for f in cs_files(base):
        names.update(decl.findall(read(f)))
    src_types[proj] = names
    print(f"{proj:24s} {len(names):4d} public types")

# ---- 2. identifiers referenced from Desktop ----
desktop = cs_files(os.path.join(ROOT, "apps", "WhatsApp.Desktop"))
xaml = []
for dirpath, dirnames, filenames in os.walk(os.path.join(ROOT, "apps", "WhatsApp.Desktop")):
    if r"\bin" in dirpath or r"\obj" in dirpath:
        continue
    for fn in filenames:
        if fn.endswith(".xaml"):
            xaml.append(os.path.join(dirpath, fn))

ident = re.compile(r"\b[A-Z][A-Za-z0-9_]{2,}\b")
desk_ids = set()
for f in desktop:
    desk_ids.update(ident.findall(strip_comments(read(f))))
for f in xaml:
    desk_ids.update(ident.findall(read(f)))

print(f"\nDesktop: {len(desktop)} .cs + {len(xaml)} .xaml -> {len(desk_ids)} distinct Cap-identifiers")

# ---- 3. which src types are never mentioned ----
print("\n=== src public types never named in Desktop ===")
total_unused = 0
for proj, names in src_types.items():
    unused = sorted(n for n in names if n not in desk_ids)
    total_unused += len(unused)
    print(f"\n{proj}: {len(unused)}/{len(names)} unused by Desktop")
    if proj in ("WhatsApp.Api", "WhatsApp.Transport", "WhatsApp.Storage.Sqlite"):
        for n in unused:
            print(f"    {n}")
print(f"\nTOTAL unused src types by Desktop: {total_unused}")

# ---- 4. which Api members does Desktop call? ----
print("\n=== Api usage from Desktop (member-level) ===")
api_members = collections.defaultdict(list)
mem = re.compile(r"^\s*public\s+(?:static\s+|async\s+|virtual\s+|override\s+|sealed\s+|new\s+)*"
                 r"[A-Za-z_<>\[\],\.\? ]+?\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(", re.M)
for f in cs_files(os.path.join(ROOT, "src", "WhatsApp.Api")):
    for m in mem.findall(read(f)):
        api_members[m].append(os.path.basename(f))

desk_blob = "\n".join(strip_comments(read(f)) for f in desktop)
called = sorted(n for n in api_members if re.search(r"\b" + re.escape(n) + r"\s*\(", desk_blob))
print(f"  Api public methods: {len(api_members)}")
print(f"  referenced from Desktop: {len(called)}")
print("\n  -- referenced --")
for c in called:
    print(f"    {c}  ({api_members[c][0]})")
