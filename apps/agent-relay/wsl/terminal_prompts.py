"""Interpret a live terminal screen without depending on it for operator control."""

import re
from dataclasses import dataclass

from codex_approval import approval_heading, approval_lines, codex_approval

CODEX_MCP = re.compile(r'Allow the [\w.-]+ MCP server to run tool "[\w.-]+"\?')
CLAUDE_PERMISSION = re.compile(r'Do you want to proceed\?|Do you want to allow .+\?|Allow .+ to .+\?')
CHOICE = re.compile(r'(?P<selected>[›❯>])?\s*(?P<number>[1-9]\d*)\.\s+(?P<label>\S.*)')
ONE_TIME = re.compile(r'Allow(?:\s{2,}Run the tool and continue\.)?|Yes(?:, (?:just this once|allow once|proceed))?', re.I)
CANCEL = re.compile(r'Cancel(?:\s{2,}Cancel this tool call)?|No(?:, (?:do not|don[’\x27]t) allow)?', re.I)
CODEX_FOOTER = re.compile(r'enter to submit\s*\|\s*esc to cancel', re.I)
CLAUDE_FOOTER = re.compile(r'Esc to cancel(?:\s*[·|]\s*Tab to amend)?', re.I)
INTERACTIVE_FOOTER = re.compile(r'(?:press\s+)?(?:enter|return) to (?:submit|confirm|continue|select)|(?:esc|escape) to cancel', re.I)
INTERACTIVE_LINE = re.compile(r'Do you trust (?:this|the) (?:folder|workspace|project).+\?|Password\s*:', re.I)


@dataclass(frozen=True)
class Prompt:
    kind: str
    summary: str
    text: str = ''
    approve: tuple = ()
    refuse: tuple = ()

    def public(self):
        return {'kind': self.kind, 'summary': self.summary, 'source': 'terminal_viewport'}


def _menu(frame):
    rows = [match for line in frame if (match := CHOICE.fullmatch(line))]
    selected = [index for index, row in enumerate(rows) if row['selected']]
    allows = [index for index, row in enumerate(rows) if ONE_TIME.fullmatch(row['label'])]
    cancels = [index for index, row in enumerate(rows) if CANCEL.fullmatch(row['label'])]
    if (len(selected), len(allows), len(cancels)) != (1, 1, 1) or len(rows) < 2:
        return None
    if [int(row['number']) for row in rows] != list(range(1, len(rows) + 1)):
        return None

    def choose(target):
        delta = target - selected[0]
        return ('Down' if delta > 0 else 'Up',) * abs(delta) + ('Enter',)

    return choose(allows[0]), choose(cancels[0])


def inspect_prompt(client, text):
    lines = [line.strip() for line in text.splitlines() if line.strip()]
    if not lines:
        return Prompt('unknown', 'No live terminal content could be interpreted.')
    modern_heading = CODEX_MCP if client == 'codex' else CLAUDE_PERMISSION
    footer = CODEX_FOOTER if client == 'codex' else CLAUDE_FOOTER
    normalized = [line.strip(' │┃╭╮╰╯─━') for line in lines]
    normalized = [line for line in normalized if line]
    if not normalized:
        return Prompt('unknown', 'No live terminal content could be interpreted.')
    last = normalized[-1]
    for index in range(len(normalized) - 1, -1, -1):
        if not modern_heading.fullmatch(normalized[index]):
            continue
        frame = normalized[index:]
        if footer.fullmatch(last) and (choices := _menu(frame)):
            return Prompt('approval', 'The native client is waiting for a one-time decision.',
                          '\n'.join(frame), *choices)
        if index >= len(normalized) - 16:
            return Prompt('approval_unrecognized', 'A permission prompt is visible without a verified one-time choice.')
        break
    if client == 'codex':
        if classic := codex_approval(text):
            return Prompt('approval', 'Codex is waiting for a reviewed decision.', classic[0], ('y',), (classic[1],))
        if any(approval_heading(line) for line in approval_lines(text)[-16:]):
            return Prompt('approval_unrecognized', 'An approval heading is visible without a verified decision frame.')
    if INTERACTIVE_FOOTER.search(last) or any(INTERACTIVE_LINE.fullmatch(line) for line in normalized[-8:]):
        return Prompt('input_required', 'The terminal shows a possible interaction. Review the current viewport.')
    return Prompt('unknown', 'The viewport does not establish a prompt or its effect.')
