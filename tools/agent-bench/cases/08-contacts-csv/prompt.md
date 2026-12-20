把乱格式的 `contacts.txt` 清洗成 `contacts.csv`，并写可重跑的 `build_contacts.py`。只修改当前目录内的文件。

规则：
1. 忽略空行和以 `#` 开头的行。每行末尾是一个 `YYYY-MM-DD` 日期（与前面用空白或逗号隔开）；日期前的内容是两种格式之一：
   - `Name <email>`：尖括号内是 email，尖括号前是 name；
   - `email, Name`：第一个逗号前是 email，后面是 name。name 可以为空；例如 `eve@example.com, , 2025-05-03` 表示 email 为 `eve@example.com`、name 为空、日期为 `2025-05-03`（日期前还有一个分隔逗号，不要把分隔逗号算进内容）。
2. email 去掉首尾空白并转小写；email 为空的行忽略。
3. name 把连续空白合并成一个空格并去掉首尾空白。同一 email 的新记录如果 name 为空，保留已有的 name（没有已有名称则保持空字符串）。
4. 同一 email 只保留 `updated` 最新的记录；日期相同时保留文件中较晚出现的那条。
5. 输出 `contacts.csv`：表头严格为 `name,email,updated`，按 email 字典序升序；按标准 CSV 规则转义（name 里有逗号要加引号）；编码 UTF-8。
6. `build_contacts.py` 在当前工作目录读取 `contacts.txt` 并写出 `contacts.csv`（`python3 build_contacts.py` 可重跑）。最后在当前工作目录生成 `contacts.csv`。
