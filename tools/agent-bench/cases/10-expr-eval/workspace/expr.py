"""Integer expression evaluator."""


def evaluate(expr: str, variables: dict[str, int] | None = None) -> int:
    tokens = expr.replace("(", " ( ").replace(")", " ) ").split()
    if not tokens:
        return 0
    position = 0

    def peek():
        return tokens[position] if position < len(tokens) else None

    def consume():
        nonlocal position
        token = peek()
        position += 1
        return token

    def parse_expression():
        value = parse_term()
        while peek() in ("+", "-"):
            operator = consume()
            right = parse_term()
            value = value + right if operator == "+" else value - right
        return value

    def parse_term():
        value = parse_atom()
        while peek() in ("*", "/"):
            operator = consume()
            right = parse_atom()
            if operator == "*":
                value = value * right
            else:
                if right == 0:
                    raise ValueError("division by zero")
                value = value // right
        return value

    def parse_atom():
        token = consume()
        if token is None:
            raise ValueError("unexpected end")
        if token == "(":
            value = parse_expression()
            if consume() != ")":
                raise ValueError("missing )")
            return value
        if token.isdigit():
            return int(token)
        raise ValueError(f"invalid token: {token}")

    result = parse_expression()
    if position != len(tokens):
        raise ValueError("trailing tokens")
    return result
