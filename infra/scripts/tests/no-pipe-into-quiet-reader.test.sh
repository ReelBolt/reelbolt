#!/usr/bin/env bash
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

cat >"$tmp/scan.py" <<'PY'
import fnmatch
import os
import re
import subprocess
import sys

SHELL_NAMES = ('.sh', '.bash', '.ksh', '.zsh', '.shlib')
SHEBANG = re.compile(r'^#! */[^ \n]*/(env +)?[abk]*sh\b')
OPERATORS = ('<<<', '<<-', ';;&', '&>>', '||', '&&', '|&', ';;', ';&', '<<', '>>', '&>', '>&', '<&', '<>', '>|', '|', '&', ';', '(', ')', '<', '>')
BOUNDARY = ('||', '&&', ';;', ';&', ';;&', ';', '&', '\n')
PREFIXES = ('!', 'time', 'command', 'builtin', 'exec', 'env', 'nice', 'nohup', 'stdbuf', 'timeout', 'sudo', 'then', 'do', 'else', '{')


class Parser:
    def __init__(self, text, line, findings):
        self.text = text
        self.pos = 0
        self.first_line = line
        self.findings = findings

    def line_at(self, pos):
        return self.first_line + self.text.count('\n', 0, pos)

    def nested(self, text, pos):
        child = Parser(text, self.line_at(pos), self.findings)
        child.commands()

    def peek(self, value):
        return self.text.startswith(value, self.pos)

    def commands(self, closer=None):
        tokens = []
        heredocs = []
        depth = 0
        word = None
        start = 0

        def flush():
            nonlocal word
            if word is not None:
                tokens.append(('word', word, start))
                word = None

        def add(value):
            nonlocal word, start
            if word is None:
                word = ''
                start = self.pos
            word += value

        while self.pos < len(self.text):
            char = self.text[self.pos]
            if self.peek('\\\n'):
                self.pos += 2
            elif char == '\\':
                add(self.text[self.pos + 1:self.pos + 2])
                self.pos += 2
            elif char == "'":
                end = self.text.find("'", self.pos + 1)
                end = len(self.text) if end < 0 else end
                body = self.text[self.pos + 1:end]
                add(body)
                self.embedded(body, self.pos + 1)
                self.pos = end + 1
            elif char == '"':
                add('')
                self.pos += 1
                body_start = self.pos
                body = self.double_quoted()
                add(body)
                self.embedded(body, body_start)
            elif char == '$' or char == '`':
                add('')
                add(self.expansion())
            elif self.peek('<(') or self.peek('>('):
                add('')
                self.pos += 2
                self.commands(')')
            elif char == '#' and word is None:
                end = self.text.find('\n', self.pos)
                self.pos = len(self.text) if end < 0 else end
            elif char in ' \t\r':
                flush()
                self.pos += 1
            elif char == '\n':
                flush()
                tokens.append(('op', '\n', self.pos))
                self.pos += 1
                for delimiter, strip, quoted, runs_shell in heredocs:
                    self.heredoc(delimiter, strip, quoted, runs_shell)
                heredocs = []
            elif self.peek('((') and word is None:
                self.arithmetic()
            else:
                operator = next((o for o in OPERATORS if self.peek(o)), None)
                if operator is None:
                    add(char)
                    self.pos += 1
                    continue
                flush()
                if operator == ')' and closer == ')' and depth == 0 and not self.in_case_pattern(tokens):
                    self.pos += 1
                    break
                if operator == '(':
                    depth += 1
                elif operator == ')':
                    depth -= 1 if depth else 0
                tokens.append(('op', operator, self.pos))
                self.pos += len(operator)
                if operator in ('<<', '<<-'):
                    heredocs.append(self.delimiter(operator, tokens))
        flush()
        self.inspect(tokens)

    def in_case_pattern(self, tokens):
        opened = 0
        pattern = False
        for kind, value, _ in tokens:
            if kind == 'word' and value == 'case':
                opened += 1
            elif kind == 'word' and value == 'in' and opened:
                pattern = True
            elif kind == 'word' and value == 'esac' and opened:
                opened -= 1
                pattern = False
            elif opened and value in (';;', ';&', ';;&'):
                pattern = True
            elif value == ')':
                pattern = False
        return pattern

    def double_quoted(self):
        body = ''
        while self.pos < len(self.text):
            char = self.text[self.pos]
            if char == '\\':
                pair = self.text[self.pos:self.pos + 2]
                body += pair[1:] if pair[1:] in ('"', '\\', '$', '`') else pair
                self.pos += 2
            elif char == '"':
                self.pos += 1
                break
            elif char == '$' or char == '`':
                body += self.expansion()
            else:
                body += char
                self.pos += 1
        return body

    def expansion(self):
        begin = self.pos
        if self.peek('$(('):
            self.pos += 1
            self.arithmetic()
        elif self.peek('$('):
            self.pos += 2
            self.commands(')')
        elif self.peek('${'):
            self.parameter()
        elif self.peek('`'):
            end = self.pos + 1
            while end < len(self.text) and self.text[end] != '`':
                end += 2 if self.text[end] == '\\' else 1
            self.nested(self.text[self.pos + 1:end], self.pos + 1)
            self.pos = end + 1
        elif self.peek("$'"):
            end = self.pos + 2
            while end < len(self.text) and self.text[end] != "'":
                end += 2 if self.text[end] == '\\' else 1
            self.pos = end + 1
        else:
            self.pos += 1
            if self.pos < len(self.text) and self.text[self.pos] in '#?@*!$-':
                self.pos += 1
        return self.text[begin:self.pos]

    def parameter(self):
        self.pos += 2
        while self.pos < len(self.text):
            char = self.text[self.pos]
            if char == '\\':
                self.pos += 2
            elif char == '}':
                self.pos += 1
                return
            elif char == '"':
                self.pos += 1
                self.double_quoted()
            elif char == "'":
                end = self.text.find("'", self.pos + 1)
                self.pos = len(self.text) if end < 0 else end + 1
            elif char == '$' or char == '`':
                self.expansion()
            else:
                self.pos += 1

    def arithmetic(self):
        depth = 0
        while self.pos < len(self.text):
            if self.text[self.pos] == '(':
                depth += 1
            elif self.text[self.pos] == ')':
                depth -= 1
                if depth == 0:
                    self.pos += 1
                    return
            self.pos += 1

    def delimiter(self, operator, tokens):
        match = re.compile(r'[ \t]*((?:\\.|\'[^\']*\'|"[^"]*"|[^\s;&|<>()])+)').match(self.text, self.pos)
        raw = match.group(1) if match else ''
        self.pos = match.end() if match else self.pos
        words = []
        for kind, value, _ in reversed(tokens[:-1]):
            if kind == 'op' and value in BOUNDARY + ('|', '(', ')'):
                break
            words.append(os.path.basename(value))
        runs_shell = any(w in ('bash', 'sh', 'ssh') for w in words)
        return re.sub(r'[\\\'"]', '', raw), operator == '<<-', bool(re.search(r'[\\\'"]', raw)), runs_shell

    def heredoc(self, delimiter, strip, quoted, runs_shell):
        begin = self.pos
        end = len(self.text)
        while self.pos < len(self.text):
            stop = self.text.find('\n', self.pos)
            stop = len(self.text) if stop < 0 else stop
            line = self.text[self.pos:stop]
            if (line.lstrip('\t') if strip else line) == delimiter:
                end = self.pos
                self.pos = stop + 1
                break
            self.pos = stop + 1
        body = self.text[begin:end]
        if runs_shell or SHEBANG.match(body):
            self.nested(body, begin)
        elif not quoted:
            scanner = Parser(body, self.line_at(begin), self.findings)
            while scanner.pos < len(body):
                if body[scanner.pos] == '\\':
                    scanner.pos += 2
                elif body[scanner.pos] in '$`':
                    scanner.expansion()
                else:
                    scanner.pos += 1

    def embedded(self, body, pos):
        if re.search(r'\bset +-[A-Za-z]*o +pipefail\b', body):
            self.nested(body, pos)

    def inspect(self, tokens):
        index = 0
        conditional = False
        cases = 0
        pattern = False
        while index < len(tokens):
            kind, value, _ = tokens[index]
            if kind == 'word':
                if value == '[[':
                    conditional = True
                elif value == ']]':
                    conditional = False
                elif value == 'case':
                    cases += 1
                elif value == 'in' and cases:
                    pattern = True
                elif value == 'esac' and cases:
                    cases -= 1
                    pattern = False
            elif value in (';;', ';&', ';;&') and cases:
                pattern = True
            elif value == ')':
                pattern = False
            elif value in ('|', '|&') and not conditional and not pattern:
                self.stage(tokens, index + 1)
            index += 1

    def stage(self, tokens, index):
        while index < len(tokens) and (tokens[index][1] in ('\n', '(', '|') or tokens[index][1] in PREFIXES
                                       or re.match(r'[A-Za-z_]\w*=|\d+[smhd]?$', tokens[index][1])
                                       or (tokens[index][1].startswith('-') and tokens[index][0] == 'word')):
            index += 1
        if index >= len(tokens) or tokens[index][0] != 'word':
            return
        name = os.path.basename(tokens[index][1])
        where = tokens[index][2]
        args = []
        index += 1
        while index < len(tokens):
            kind, value, _ = tokens[index]
            if kind == 'word':
                args.append(value)
            elif value in ('>', '>>', '&>', '&>>', '>|', '>&', '<&', '<', '<<<') and index + 1 < len(tokens):
                if args and args[-1].isdigit():
                    args.pop()
                index += 1
            else:
                break
            index += 1
        ignored = False
        while index < len(tokens) and tokens[index][1] not in BOUNDARY:
            index += 1
        if index + 1 < len(tokens) and tokens[index][1] == '||':
            ignored = tokens[index + 1][1] in ('true', ':')
        reason = early_exit(name, args, ignored)
        if reason:
            self.findings.append((self.line_at(where), reason))


def early_exit(name, args, ignored):
    if name in ('grep', 'egrep', 'fgrep', 'zgrep'):
        skip = False
        for arg in args:
            if skip:
                skip = False
            elif arg == '--':
                break
            elif arg in ('--quiet', '--silent', '--files-with-matches', '--files-without-match') or arg.startswith('--max-count'):
                return name + ' ' + arg
            elif re.match(r'-[^-]', arg):
                for offset, flag in enumerate(arg[1:], 1):
                    if flag in 'qlLm':
                        return name + ' ' + arg
                    if flag in 'efABCdD':
                        skip = offset == len(arg) - 1
                        break
        return None
    if ignored:
        return None
    if name == 'head':
        return 'head'
    if name == 'sed' and any(re.search(r'(^|[;{/\n]|\d|\$)\s*[qQ]\s*\d*\s*($|[;}\n])', a) for a in args if not a.startswith('-')):
        return 'sed with q'
    if name in ('awk', 'gawk', 'mawk'):
        for arg in args:
            main = re.sub(r'\bEND\s*\{(?:[^{}]|\{[^{}]*\})*\}', '', arg)
            if re.search(r'\bexit\b', main):
                return 'awk with exit'
    return None


def scan_shell(text, line=1):
    findings = []
    Parser(text, line, findings).commands()
    return findings


def indent(line):
    return len(line) - len(line.lstrip(' '))


def scan_workflow(text):
    lines = text.split('\n')
    findings = []
    number = 0
    while number < len(lines):
        match = re.match(r'^( *)(- +)?run:(?: +(.*))?$', lines[number])
        if not match:
            number += 1
            continue
        column = len(match.group(1)) + len(match.group(2) or '')
        value = (match.group(3) or '').strip()
        end = number + 1
        while end < len(lines) and (not lines[end].strip() or indent(lines[end]) > column):
            end += 1
        body = lines[number + 1:end]
        if re.match(r'[|>][-+0-9]*$', value):
            width = min((indent(b) for b in body if b.strip()), default=0)
            script = ('\n' if value[0] == '|' else ' ').join(b[width:] for b in body)
            first = number + 2
        else:
            script = ' '.join([value] + [b.strip() for b in body]).strip()
            if len(script) > 1 and script[0] == script[-1] and script[0] in '\'"':
                script = script[1:-1]
            first = number + 1
        top = number
        while top > 0 and not re.match(' ' * max(column - 2, 0) + '- ', lines[top]):
            top -= 1
        bottom = end
        while bottom < len(lines) and (not lines[bottom].strip() or indent(lines[bottom]) >= column):
            bottom += 1
        shell = None
        for candidate in lines[top:number] + lines[end:bottom]:
            found = re.match(r'^(?: {%d}| {%d}- )shell:\s*(.+?)\s*$' % (column, max(column - 2, 0)), candidate)
            if found:
                shell = found.group(1)
        interpreter = shell.split()[0] if shell else 'bash'
        if interpreter == 'bash' or (interpreter == 'sh' and 'pipefail' in script):
            findings += scan_shell(script, first)
        number = end
    return findings


def listing(root):
    try:
        out = subprocess.run(['git', '-C', root, 'ls-files', '-z', '-co', '--exclude-standard'], check=True, capture_output=True).stdout
        return [p for p in out.decode().split('\0') if p]
    except (OSError, subprocess.CalledProcessError):
        found = []
        for base, dirs, files in os.walk(root):
            dirs[:] = [d for d in dirs if d not in ('.git', 'node_modules')]
            found += [os.path.relpath(os.path.join(base, f), root) for f in files]
        return found


def entries(path):
    with open(path) as handle:
        cleaned = [line.split('#')[0].strip() for line in handle]
    return [c.lstrip('?') for c in cleaned if c]


def matches(path, entry):
    if entry.endswith('/**'):
        return path.startswith(entry[:-2])
    if entry.endswith('/'):
        return path.startswith(entry)
    if '/' in entry:
        return fnmatch.fnmatchcase(path, entry)
    return fnmatch.fnmatchcase(os.path.basename(path), entry)


def exported(root, paths):
    tool = os.path.join(root, 'tools/open-source-export')
    manifest = os.path.join(tool, 'export-manifest.txt')
    if not os.path.isfile(manifest):
        return [(p, p) for p in paths]
    excluded = entries(manifest)
    allowed = entries(os.path.join(tool, 'infra-allowlist.txt'))
    overlay = 'tools/open-source-export/overlay/'
    chosen = []
    for path in paths:
        if path.startswith(overlay):
            chosen.append((path, path[len(overlay):]))
        elif any(matches(path, e) for e in excluded):
            continue
        elif path.startswith('infra/') and not any(matches(path, e) for e in allowed):
            continue
        else:
            chosen.append((path, path))
    return chosen


def scan_file(full, public):
    if not os.path.isfile(full) or os.path.islink(full):
        return None
    workflow = re.match(r'\.github/(workflows/[^/]+|actions/.+/action)\.ya?ml$', public)
    base = os.path.basename(public)
    named = base.endswith(SHELL_NAMES)
    if not (workflow or named or '.' not in base):
        return None
    with open(full, errors='replace') as handle:
        text = handle.read()
    if workflow:
        return scan_workflow(text)
    if named or SHEBANG.match(text):
        return scan_shell(text)
    return None


def main():
    if sys.argv[1] == '--file':
        findings = scan_file(sys.argv[2], sys.argv[3]) or []
        for line, reason in findings:
            print('%d: %s' % (line, reason))
        return
    root = sys.argv[1]
    total = 0
    scanned = 0
    for path, public in sorted(exported(root, listing(root))):
        findings = scan_file(os.path.join(root, path), public)
        if findings is None:
            continue
        scanned += 1
        for line, reason in sorted(set(findings)):
            total += 1
            print('%s:%d: pipe into an early-exiting reader: %s' % (path, line, reason))
    print('%d files scanned, %d findings' % (scanned, total))
    sys.exit(1 if total or not scanned else 0)


main()
PY

fail=0
count() { python3 -I "$tmp/scan.py" --file "$1" "$2" | wc -l; }
expect() {
  local label="$1" want="$2" name="$3" got
  cat >"$tmp/fixture"
  got="$(count "$tmp/fixture" "$name")"
  if [ "$got" -eq "$want" ]; then
    echo "ok   $label"
  else
    echo "FAIL $label: want $want findings, got $got"
    fail=1
  fi
}

expect 'single line -q' 1 a.sh <<'EOF'
printf '%s\n' "$x" | grep -q y
EOF
expect 'flag variants' 9 a.sh <<'EOF'
a | grep -Eq y
a | grep -qF y
a | grep -Fxq y
a | grep --quiet y
a | grep --max-count=1 y
a | grep -m1 y
a | egrep -l y
a | LC_ALL=C grep -i -L y
a |& command grep -e y -q
EOF
expect 'pipe ends the line' 1 a.sh <<'EOF'
a |
  grep -q y
EOF
expect 'pipe starts the next line' 1 a.sh <<'EOF'
a \
  | grep -q y
EOF
expect 'backslash after the pipe' 1 a.sh <<'EOF'
a | \
  grep -q y
EOF
expect 'comment between pipe and reader' 1 a.sh <<'EOF'
a |
  # why
  grep -q y
EOF
expect 'inside substitutions and groups' 4 a.sh <<'EOF'
x="$(a | head -n1)"
y=`a | head -1`
while read -r l; do :; done < <(a | grep -q y)
a | { grep -q y; }
EOF
expect 'head, sed q and awk exit' 4 a.sh <<'EOF'
a | head
a | sed -n '/x/{p;q}'
a | sed 1q
a | awk '/x/ { print; exit }'
EOF
expect 'shell fed by heredoc or -c with pipefail' 2 a.sh <<'EOF'
ssh host bash -s <<'REMOTE'
a | grep -q y
REMOTE
bash -c 'set -euo pipefail; a | grep -q y'
EOF
expect 'safe forms' 0 a.sh <<'EOF'
grep -q y <<<"$x"
grep -q y file
grep -q y < <(a)
a | grep y
a | grep -c y
a | grep y >/dev/null
a | grep y >/dev/null 2>&1
a | grep -e -q
a | grep y 2>/dev/null
a | sed -n '1p'
a | sed 's/q/x/'
a | awk '{ n++ } END { exit !n }'
a | head -1 || true
a || grep -q y file
echo 'a | grep -q y'
echo "a | grep -q y"
# a | grep -q y
case "$x" in cat|head) : ;; esac
[[ $x =~ (a|head) ]]
cat >f <<'DOC'
a | grep -q y
DOC
EOF
expect 'workflow with shell: bash' 1 .github/workflows/a.yml <<'EOF'
jobs:
  j:
    steps:
      - name: s
        shell: bash
        run: a | grep -q y
EOF
expect 'workflow with set -o pipefail over lines' 1 .github/workflows/a.yml <<'EOF'
jobs:
  j:
    steps:
      - run: |
          set -o pipefail
          a |
            grep -q y
EOF
expect 'workflow with no shell, which actionlint lints with pipefail' 1 .github/workflows/a.yml <<'EOF'
jobs:
  j:
    steps:
      - run: |
          a | head -1
EOF
expect 'workflow with shells that have no pipefail' 0 .github/workflows/a.yml <<'EOF'
jobs:
  j:
    steps:
      - shell: sh
        run: a | grep -q y
      - shell: pwsh
        run: a | head -1
EOF

[ "$fail" -eq 0 ] || exit 1
python3 -I "$tmp/scan.py" "$root"
