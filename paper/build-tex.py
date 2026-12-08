#!/usr/bin/env python3
"""Generate the IEEEtran LaTeX file from the markdown manuscript.

Usage: build-tex.py ambitdb-gist-authz-2026.md ambitdb-gist-authz-2026.tex

Adapted directly from the SqlOS paper pipeline so formatting, typography,
booktabs floats, pgfplots charts, vector diagrams, and cross-references match
IEEEtran conference standards cleanly.
"""
import re
import subprocess
import sys
from collections import Counter
from pathlib import Path

src = Path(sys.argv[1])
out = Path(sys.argv[2])
work = out.parent / "tex-work"
work.mkdir(exist_ok=True)
figures_dir = out.parent / "figures"

text = src.read_text(encoding="utf-8")
lines = text.split("\n")

title = lines[0].lstrip("# ").strip()
author = lines[2].strip()
abstract_line = next(l for l in lines if l.startswith("**Abstract.**"))
abstract = abstract_line[len("**Abstract.**"):].strip()

start = next(i for i, l in enumerate(lines) if l.startswith("## 1. Introduction"))
ref_start = next(i for i, l in enumerate(lines) if l.strip() == "## References")
body_lines = lines[start:ref_start]
ref_lines = [l for l in lines[ref_start + 1:] if l.strip()]

# ---- Citations: numbered in order of first citation in the body ----
order = []
for m in re.finditer(r"\[@([\w-]+)\]", "\n".join(body_lines)):
    if m.group(1) not in order:
        order.append(m.group(1))
refs = {}
for l in ref_lines:
    m = re.match(r"^\[@([\w-]+)\] (.*)$", l)
    if m:
        refs[m.group(1)] = m.group(2)
missing = [k for k in order if k not in refs]
assert not missing, f"cited but not in the reference list: {missing}"
unused = [k for k in refs if k not in order]
number = {k: i + 1 for i, k in enumerate(order)}


def cite(s: str) -> str:
    return re.sub(r"\[@([\w-]+)\]", lambda m: "\\cite{ref%d}" % number[m.group(1)], s)


def plain(s: str) -> str:
    """Dashes and similar punctuation in ASCII form; pandoc's smart extension restores them."""
    return (
        s.replace("\u2013", "--")
        .replace("\u2014", "---")
        .replace("\u2026", "...")
        .replace("\u2032", "'")
        .replace("\u00d7", "x")
    )


def code_ascii(s: str) -> str:
    for a, b in [
        ("\u2190", "<-"),
        ("\u2264", "<="),
        ("\u2265", ">="),
        ("\u2014", "-"),
        ("\u2013", "-"),
        ("\u2026", "..."),
        ("\u2192", "->"),
        ("\u2208", "in"),
        ("\u2229", "cap"),
        ("\u222a", "cup"),
    ]:
        s = s.replace(a, b)
    return s


# ---- Body preprocessing ----
converted = []
in_code = False
algorithms = []           # list of (idx, caption, lines)
pending_algorithm = None
in_algorithm = False
figure_numbers = {}       # placeholder key -> markdown figure number
for l in body_lines:
    if l.startswith("```"):
        if in_algorithm:
            in_algorithm = False
            continue
        if pending_algorithm is not None and not in_code:
            idx = len(algorithms) + 1
            algorithms.append((idx, pending_algorithm, []))
            pending_algorithm = None
            in_algorithm = True
            converted.append(f"ALGPLACEHOLDER{idx}")
            continue
        in_code = not in_code
        converted.append("```")  # drop language tags so pandoc emits plain verbatim
        continue
    if in_algorithm:
        algorithms[-1][2].append(code_ascii(l))
        continue
    if in_code:
        converted.append(code_ascii(l))
        continue
    if l.strip() == "---":
        continue
    am = re.match(r"^<!-- algorithm: (.*) -->$", l.strip())
    if am:
        pending_algorithm = am.group(1)
        continue
    m = re.match(r"^(#{2,3}) (\d+(?:\.\d+)*)\.? (.*)$", l)
    if m:
        label = "sec-" + m.group(2).replace(".", "-")
        converted.append(f"{m.group(1)} {m.group(3)} {{#{label}}}")
        continue
    cm = re.match(r"^\[Chart ([\w-]+), Figure (\d+): (.*)\]$", l.strip())
    if cm:
        key = cm.group(1).replace("-", "")
        figure_numbers[key] = cm.group(2)
        converted += [f"CHARTPLACEHOLDER{key}", "", f"CHARTCAPTION{key}: {cite(plain(cm.group(3)))}"]
        continue
    im = re.match(r"^!\[Figure (\d+)\.\s*(.*?)\]\(figures/([\w-]+)\.svg\)$", l.strip())
    if im:
        key = im.group(3).replace("-", "")
        figure_numbers[key] = im.group(1)
        converted += [f"IMGPLACEHOLDER{key}", "", f"IMGCAPTION{key}: {cite(plain(im.group(2)))}"]
        continue
    converted.append(cite(plain(l)))

md_body = "\n".join(converted)
(work / "body.md").write_text(md_body, encoding="utf-8")

res = subprocess.run(
    [
        "pandoc",
        str(work / "body.md"),
        "-f",
        "markdown+smart",
        "-t",
        "latex",
        "--wrap=none",
        "--columns=150",
        "--shift-heading-level-by=-1",
    ],
    capture_output=True,
    text=True,
    check=True,
)
tex = res.stdout
(work / "raw.tex").write_text(tex, encoding="utf-8")
tex = tex.replace("(\\linewidth", "(\\columnwidth")
tex = re.sub(r"\\section\{AI Disclosure\}(\\label\{[^}]*\})?", r"\\section*{AI Disclosure}", tex)

# Convert pandoc longtables to IEEEtran booktabs table / table* floats
longtable = re.compile(
    r"(?:\\textbf\{(Table \d+\.[^\n]*?)\}\n\n)?"
    r"\{\\def\\LTcaptype\{none\} % do not increment counter\n"
    r"\\begin\{longtable\}\[\]\{(.*?@\{\}\})\n"
    r"(.*?)\\endhead\n"
    r"\\bottomrule\\noalign\{\}\n\\endlastfoot\n"
    r"(.*?)\\end\{longtable\}\n\}",
    re.S,
)
SINGLE_COLUMN_TABLES = {"1"}


def to_float(m):
    caption, spec, header, body = m.groups()
    spec = spec[:-1]
    number_ = re.search(r"Table (\d+)\.", caption).group(1) if caption else None
    wide = caption is not None and number_ not in SINGLE_COLUMN_TABLES
    width = "\\textwidth" if wide else "\\columnwidth"
    spec = spec.replace("\\columnwidth", width)
    tabular = [
        "\\scriptsize",
        "\\begin{adjustbox}{max width=" + width + "}",
        "\\begin{tabular}{" + spec + "}",
        header.rstrip("\n"),
        body.rstrip("\n"),
        "\\bottomrule",
        "\\end{tabular}",
        "\\end{adjustbox}",
    ]
    if caption:
        caption = re.sub(r"^Table \d+\.\s*", "", caption)
        env = "table*" if wide else "table"
        return "\n".join(
            [
                "\\begin{" + env + "}[!tp]",
                "\\centering",
                "\\caption{" + caption + "}",
                "\\label{tab:" + number_ + "}",
            ]
            + tabular
            + ["\\end{" + env + "}"]
        )
    return "\n".join(["\\begin{center}"] + tabular + ["\\end{center}"])


tex, n_tables = longtable.subn(to_float, tex)
assert "longtable" not in tex, "a table was not converted"
tex = tex.replace("\\begin{verbatim}", "\\begin{lstlisting}[style=pseudo]").replace(
    "\\end{verbatim}", "\\end{lstlisting}"
)

# ---- Algorithms ----
for idx, caption, code in algorithms:
    block = "\n".join(
        [
            "\\begin{algorithm}[!t]",
            "\\caption{" + caption + "}",
            "\\label{alg:" + str(idx) + "}",
            "\\begin{lstlisting}[style=pseudo]",
        ]
        + code
        + ["\\end{lstlisting}", "\\end{algorithm}"]
    )
    tex = tex.replace(f"ALGPLACEHOLDER{idx}", block)

# ---- Charts (pgfplots) built verbatim from verified snapshots & Paper 2 ----
charts = {
    "callers1m": r"""
\begin{figure}[!t]
\centering
\begin{tikzpicture}
\begin{axis}[
    ybar, bar width=3.4pt, ymode=log, log origin=infty, ymin=0.2, ymax=60000,
    symbolic x coords={Admin,Region,Store,Far-end tail,100 stores,Scoped SQL},
    xtick=data, x tick label style={rotate=28, anchor=east, font=\scriptsize},
    ylabel={Median latency (ms, log scale)}, width=0.97\columnwidth, height=5.5cm,
    enlarge x limits=0.11, grid=major, grid style={gray!15},
    legend style={font=\scriptsize, at={(0.5,1.03)}, anchor=south, legend columns=2},
    every axis label/.style={font=\small}, every tick label/.style={font=\scriptsize},
]
\addplot[fill=red!55!black, draw=red!55!black] coordinates {
    (Admin,0.925) (Region,199.591) (Store,3852.014) (Far-end tail,20159.665) (100 stores,40.944) (Scoped SQL,0.754)
};
\addplot[fill=gray!55, draw=gray!70!black] coordinates {
    (Admin,14.0) (Region,18.6) (Store,22.6) (Far-end tail,16.4) (100 stores,21.8) (Scoped SQL,12.8)
};
\addplot[fill=blue!65!black, draw=blue!65!black] coordinates {
    (Admin,0.724) (Region,0.547) (Store,0.614) (Far-end tail,0.383) (100 stores,0.589) (Scoped SQL,1.604)
};
\legend{Plain RLS (PG17), Projections [@projections] (PG16), AmbitDB GiST (PG17)}
\end{axis}
\end{tikzpicture}
\caption{CAPTION}
\label{LABEL}
\end{figure}
""",
    "ablation": r"""
\begin{figure}[!t]
\centering
\begin{tikzpicture}
\begin{axis}[
    ybar, bar width=3.3pt, ymode=log, log origin=infty, ymin=50, ymax=15000000,
    symbolic x coords={Region,Store (mid),Mid-tree far,Tail far},
    xtick=data, x tick label style={rotate=22, anchor=east, font=\scriptsize},
    ylabel={8 KB buffer hits (log scale)}, width=0.97\columnwidth, height=5.5cm,
    enlarge x limits=0.16, grid=major, grid style={gray!15},
    legend style={font=\scriptsize, at={(0.5,1.03)}, anchor=south, legend columns=2},
    every axis label/.style={font=\small}, every tick label/.style={font=\scriptsize},
]
\addplot[fill=red!55!black, draw=red!55!black] coordinates {
    (Region,49786) (Store (mid),927687) (Mid-tree far,4925935) (Tail far,4907116)
};
\addplot[fill=gray!55, draw=gray!70!black] coordinates {
    (Region,234) (Store (mid),2497) (Mid-tree far,12142) (Tail far,12095)
};
\addplot[fill=orange!75!black, draw=orange!75!black] coordinates {
    (Region,234) (Store (mid),2497) (Mid-tree far,12117) (Tail far,109)
};
\addplot[fill=blue!65!black, draw=blue!65!black] coordinates {
    (Region,137) (Store (mid),165) (Mid-tree far,498) (Tail far,109)
};
\legend{Plain RLS, GiST sort-only, GiST Euler-only, GiST full (Euler+Bloom)}
\end{axis}
\end{tikzpicture}
\caption{CAPTION}
\label{LABEL}
\end{figure}
""",
    "scaling": r"""
\begin{figure*}[!tp]
\centering
\begin{tikzpicture}
\begin{loglogaxis}[
    name=leftplot,
    title={(a) Table size scaling ($D=6$, $P=20$)},
    title style={font=\small},
    xlabel={Table size $N$ (products)}, ylabel={Median latency (ms)},
    width=0.47\textwidth, height=5.3cm, grid=major, grid style={gray!20},
    xmin=8000, xmax=1300000, ymin=0.2, ymax=40000,
    xtick={10000,100000,1000000}, xticklabels={10k,100k,1M},
    legend style={font=\scriptsize, at={(0.97,0.34)}, anchor=east, legend columns=1, fill=white, fill opacity=0.9, text opacity=1},
    every axis label/.style={font=\small}, every tick label/.style={font=\scriptsize},
]
\addplot[color=red!65!black, thick, mark=square*] coordinates {(10000,144.259) (100000,1863.367) (1000000,20493.280)};
\addplot[color=red!45!orange, thick, dashed, mark=triangle*] coordinates {(10000,30.454) (100000,360.264) (1000000,3852.014)};
\addplot[color=blue!65!black, thick, mark=*] coordinates {(10000,0.371) (100000,0.442) (1000000,0.906)};
\addplot[color=green!55!black, thick, dashed, mark=diamond*] coordinates {(10000,0.438) (100000,0.529) (1000000,0.614)};
\legend{Plain RLS (mid-tree far), Plain RLS (mid store), AmbitDB (mid-tree far), AmbitDB (mid store)}
\end{loglogaxis}

\begin{loglogaxis}[
    at={(leftplot.outer east)}, anchor=outer west, xshift=0.6cm,
    title={(b) Grant fan-out scaling ($N=1\text{M}$, $D=6$, $P=20$)},
    title style={font=\small},
    xlabel={Number of granted scopes $k$}, ylabel={Median latency (ms)},
    width=0.47\textwidth, height=5.3cm, grid=major, grid style={gray!20},
    xmin=0.8, xmax=15000, ymin=0.2, ymax=800,
    xtick={1,10,100,1000,10000}, xticklabels={1,10,100,1k,10k},
    legend style={font=\scriptsize, at={(0.03,0.97)}, anchor=north west, legend columns=1},
    every axis label/.style={font=\small}, every tick label/.style={font=\scriptsize},
]
\addplot[color=gray!65!black, thick, dashed, mark=square*] coordinates {(1,15.5) (10,16.3) (45,17.8) (100,20.2) (500,38.9) (10000,390.2)};
\addplot[color=orange!75!black, thick, dotted, mark=triangle*] coordinates {(1,1.132) (10,1.574) (50,1.291) (100,1.457) (200,1.874) (500,2.642) (10000,59.794)};
\addplot[color=blue!65!black, thick, mark=*] coordinates {(1,0.617) (10,0.735) (50,0.742) (100,0.589) (200,0.722) (500,0.621) (10000,1.723)};
\legend{Projections [@projections] (PG16), AmbitDB baseline (PR 1), AmbitDB optimized (PR 4)}
\end{loglogaxis}
\end{tikzpicture}
\caption{CAPTION}
\label{LABEL}
\end{figure*}
""",
}

for key, fig in charts.items():
    cap = re.search(r"CHARTCAPTION" + key + r": ([^\n]*)", tex)
    caption = cap.group(1) if cap else ""
    tex = re.sub(r"CHARTCAPTION" + key + r": [^\n]*\n?", "", tex)
    fig = cite(fig).replace("CAPTION", caption).replace("LABEL", "fig:" + figure_numbers[key])
    tex = tex.replace("CHARTPLACEHOLDER" + key, fig)

# ---- Diagrams: full-width figures from the PDF rendering of each SVG ----
IMG_NAMES = {
    "twodimtrap": "two-dim-trap",
    "eulerintervals": "euler-intervals",
    "gistbloomtrace": "gist-bloom-trace",
    "securityboundary": "security-boundary",
}
for key in re.findall(r"IMGPLACEHOLDER(\w+)", tex):
    name = IMG_NAMES[key]
    ext = "pdf" if (figures_dir / f"{name}.pdf").exists() else "png"
    cap = re.search(r"IMGCAPTION" + key + r": ([^\n]*)", tex)
    caption = cap.group(1) if cap else ""
    tex = re.sub(r"IMGCAPTION" + key + r": [^\n]*\n?", "", tex)
    fig = "\n".join(
        [
            "\\begin{figure*}[!tp]",
            "\\centering",
            "\\includegraphics[width=\\textwidth]{figures/" + name + "." + ext + "}",
            "\\caption{" + caption + "}",
            "\\label{fig:" + figure_numbers[key] + "}",
            "\\end{figure*}",
        ]
    )
    tex = tex.replace("IMGPLACEHOLDER" + key, fig)

# ---- Cross-references ----
labels = set(re.findall(r"\\label\{([^}]*)\}", tex))


def ref(label: str) -> str:
    assert label in labels, f"no label {label}; available={sorted(labels)}"
    return "\\ref{" + label + "}"


tex = re.sub(r"Section (\d+(?:\.\d+)?)", lambda m: "Section~" + ref("sec-" + m.group(1).replace(".", "-")), tex)
tex = re.sub(
    r"Tables (\d+) and (\d+)",
    lambda m: "Tables~" + ref("tab:" + m.group(1)) + " and~" + ref("tab:" + m.group(2)),
    tex,
)
tex = re.sub(r"Table (\d+)", lambda m: "Table~" + ref("tab:" + m.group(1)), tex)
tex = re.sub(r"Fig\.(?:~| |\\ )(\d+)", lambda m: "Fig.~" + ref("fig:" + m.group(1)), tex)
tex = re.sub(r"Algorithm (\d+)", lambda m: "Algorithm~" + ref("alg:" + m.group(1)), tex)


# ---- Bibliography ----
def esc(s: str) -> str:
    return (
        s.replace("\\", r"\textbackslash{}")
        .replace("&", r"\&")
        .replace("#", r"\#")
        .replace("_", r"\_")
        .replace("%", r"\%")
        .replace("$", r"\$")
    )


bib = ["\\begin{thebibliography}{" + str(len(order)) + "}"]
for key in order:
    body = refs[key]
    urls = re.findall(r"https?://\S+", body)
    body_no_urls = re.sub(r"https?://\S+", "URLTOKEN", body)
    body_esc = esc(body_no_urls)
    for u in urls:
        u = u.rstrip(".,;")
        body_esc = body_esc.replace("URLTOKEN", "\\url{" + u + "}", 1)
    body_esc = plain(body_esc)
    body_esc = re.sub(r"\*([^*]+)\*", r"\\emph{\1}", body_esc)
    body_esc = re.sub(r'"([^"]*)"', r"``\1''", body_esc)
    bib.append(f"\\bibitem{{ref{number[key]}}} {body_esc}")
bib.append("\\end{thebibliography}")

preamble = r"""\documentclass[conference]{IEEEtran}

% ---- Packages ----
\usepackage{iftex}
\ifPDFTeX
  \usepackage[utf8]{inputenc}
\fi
\usepackage[T1]{fontenc}
\usepackage{amsmath,amssymb,amsthm}
\usepackage{algorithm}
\usepackage{booktabs}
\usepackage{array}
\usepackage{calc}
\usepackage{adjustbox}
\usepackage{graphicx}
\usepackage{tikz}
\usepackage{pgfplots}
\pgfplotsset{compat=1.18}
\usepackage{listings}
\usepackage[varqu]{zi4}
\usepackage{xcolor}
\usepackage{textcomp}
\usepackage{balance}
\usepackage{url}
\usepackage{cite}
\usepackage{hyperref}
\hypersetup{hidelinks}

% pandoc helpers
\providecommand{\tightlist}{\setlength{\itemsep}{0pt}\setlength{\parskip}{0pt}}

% ---- Float placement ----
\setcounter{topnumber}{3}
\setcounter{dbltopnumber}{3}
\setcounter{totalnumber}{6}
\renewcommand{\topfraction}{0.95}
\renewcommand{\dbltopfraction}{0.95}
\renewcommand{\textfraction}{0.05}
\renewcommand{\floatpagefraction}{0.8}
\renewcommand{\dblfloatpagefraction}{0.8}
\makeatletter
\setlength{\@fptop}{0pt}
\setlength{\@fpsep}{14pt}
\setlength{\@fpbot}{0pt plus 1fil}
\setlength{\@dblfptop}{0pt}
\setlength{\@dblfpsep}{14pt}
\setlength{\@dblfpbot}{0pt plus 1fil}
\makeatother

% ---- Pseudocode and code listing style ----
\lstdefinestyle{pseudo}{
  basicstyle=\ttfamily\scriptsize,
  keywordstyle=\bfseries,
  showstringspaces=false,
  breaklines=true,
  breakatwhitespace=true,
  frame=single,
  framesep=2pt,
  xleftmargin=4pt,
  xrightmargin=4pt,
  aboveskip=6pt,
  belowskip=4pt,
  columns=fullflexible,
  morekeywords={ALGORITHM,FUNCTION,LOOP,WHILE,EXIT,RETURN,FOR,EACH,IN,IF,ELSE,THEN,AND,OR,NOT,CONTINUE,TRUE,FALSE}
}

\raggedbottom

\begin{document}
"""

tex_title = title.replace("&", "\\&")

abstract_tex = subprocess.run(
    ["pandoc", "-f", "markdown+smart", "-t", "latex", "--wrap=none"],
    input=plain(abstract),
    capture_output=True,
    text=True,
    check=True,
).stdout.strip()

doc = (
    preamble
    + "\\title{"
    + tex_title
    + "}\n"
    + "\\author{\\IEEEauthorblockN{"
    + author
    + "}}\n"
    + "\\maketitle\n\n"
    + "\\begin{abstract}\n"
    + abstract_tex
    + "\n\\end{abstract}\n\n"
    + tex
    + "\n\\balance\n\n"
    + "\n".join(bib)
    + "\n\n\\end{document}\n"
)
out.write_text(doc, encoding="utf-8")

# ---- Sanity checks ----
envs = re.findall(r"\\begin\{(\w+\*?)\}", doc)
ends = re.findall(r"\\end\{(\w+\*?)\}", doc)
cb, ce = Counter(envs), Counter(ends)
bad = {k: (cb[k], ce[k]) for k in set(cb) | set(ce) if cb[k] != ce[k]}
print("environments unbalanced:", bad or "none")
in_lst = False
stray = []
for i, l in enumerate(doc.split("\n"), 1):
    if "\\begin{lstlisting}" in l:
        in_lst = True
    if "\\end{lstlisting}" in l:
        in_lst = False
        continue
    if not in_lst and any(ord(c) > 127 for c in l):
        stray.append((i, "".join(c for c in l if ord(c) > 127)))
print("non-ASCII outside listings:", stray[:20] or "none")
print(
    "tables:",
    doc.count("\\begin{table}") + doc.count("\\begin{table*}"),
    "figures:",
    doc.count("\\begin{figure}"),
    "wide figures:",
    doc.count("\\begin{figure*}"),
    "algorithms:",
    doc.count("\\begin{algorithm}"),
    "bibitems:",
    doc.count("\\bibitem"),
)
print("references in the list but never cited:", unused or "none")
print(
    "leftover markers:",
    re.findall(
        r"(?:IMG|CHART|ALG)\w*PLACEHOLDER\w*|(?:IMG|CHART)CAPTION\w*|LTcaptype|longtable|\[@",
        doc,
    )
    or "none",
)
print("sections:", re.findall(r"\\section\*?\{([^}]*)\}", doc))
print("lines:", doc.count("\n"))
