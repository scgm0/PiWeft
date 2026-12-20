"""Reference solution (not part of the task workspace)."""
import re

TOKEN_RE = re.compile(r"\s*(?:(\d+)|([A-Za-z_][A-Za-z0-9_]*)|([+\-*/()]))")


def _tokenize(expr: str) -> list[tuple[str, str]]:
    if not isinstance(expr, str):
        raise ValueError("expression must be a string")
    tokens: list[tuple[str, str]] = []
    position = 0
    while position < len(expr):
        if expr[position].isspace():
            position += 1
            continue
        match = TOKEN_RE.match(expr, position)
        if match is None or match.end() == position:
            raise ValueError(f"invalid character at {position}")
        number, name, symbol = match.groups()
        if number is not None:
            tokens.append(("number", number))
        elif name is not None:
            tokens.append(("name", name))
        else:
            tokens.append(("symbol", symbol))
        position = match.end()
    if not tokens:
        raise ValueError("empty expression")
    return tokens


class _Parser:
    def __init__(self, tokens, variables):
        self.tokens = tokens
        self.position = 0
        self.variables = variables

    def peek(self):
        if self.position < len(self.tokens):
            return self.tokens[self.position]
        return None

    def consume(self):
        token = self.peek()
        if token is None:
            raise ValueError("unexpected end")
        self.position += 1
        return token

    def parse(self) -> int:
        value = self.expression()
        if self.position != len(self.tokens):
            raise ValueError("trailing tokens")
        return value

    def expression(self) -> int:
        value = self.term()
        while self.peek() in (("symbol", "+"), ("symbol", "-")):
            _, symbol = self.consume()
            right = self.term()
            value = value + right if symbol == "+" else value - right
        return value

    def term(self) -> int:
        value = self.factor()
        while self.peek() in (("symbol", "*"), ("symbol", "/")):
            _, symbol = self.consume()
            right = self.factor()
            if symbol == "*":
                value *= right
            else:
                if right == 0:
                    raise ValueError("division by zero")
                quotient = abs(value) // abs(right)
                value = -quotient if (value < 0) != (right < 0) else quotient
        return value

    def factor(self) -> int:
        token = self.peek()
        if token in (("symbol", "+"), ("symbol", "-")):
            _, symbol = self.consume()
            value = self.factor()
            return value if symbol == "+" else -value
        return self.atom()

    def atom(self) -> int:
        kind, value = self.consume()
        if kind == "number":
            return int(value)
        if kind == "name":
            if not isinstance(self.variables, dict) or value not in self.variables:
                raise ValueError(f"undefined variable: {value}")
            resolved = self.variables[value]
            if isinstance(resolved, bool) or not isinstance(resolved, int):
                raise ValueError(f"variable {value} is not an int")
            return resolved
        if kind == "symbol" and value == "(":
            inner = self.expression()
            closing = self.consume()
            if closing != ("symbol", ")"):
                raise ValueError("missing )")
            return inner
        raise ValueError(f"unexpected token: {value}")


def evaluate(expr: str, variables: dict[str, int] | None = None) -> int:
    variables = {} if variables is None else variables
    return _Parser(_tokenize(expr), variables).parse()
