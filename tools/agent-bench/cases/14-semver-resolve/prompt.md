修复并补全当前目录的 `semver` 包，实现 SemVer 版本比较、约束匹配和依赖解析，并让 `python3 -m semver.cli registry.json requirements.json` 输出一行 JSON。只修改当前目录内的文件。

1. 版本解析 `semver.version.parse_version(text)`：
   - 格式 `MAJOR.MINOR.PATCH[-PRERELEASE]`，前后空白忽略。三个数字是非负整数且不能有前导零（`0` 除外）。
   - 预发布部分由 `.` 分隔的若干非空标识符，每个只含 `[0-9A-Za-z-]`；纯数字标识符同样不能有前导零。不支持 `+build`。
   - 返回的 `Version` 对象支持 `==`、`<`、`<=`、`>`、`>=` 比较和 `str()`（输出规范版本串）；非法输入（含非字符串）抛 `ValueError`。
   - 优先级按 SemVer 2.0：先比较 major/minor/patch；无预发布 > 有预发布；预发布标识符从左到右比较，纯数字按数值比较且低于字母数字标识符，字母数字按 ASCII 字典序，前缀相同时标识符列表较短者更小。
2. 约束匹配 `semver.range.satisfies(version, constraint)`（`version` 可为版本串或 `Version`）：
   - 约束是空白分隔的比较子列表（AND），每个比较子如下：`*`（任意版本）；`x.y.z` 或 `=x.y.z`（优先级相等）；`>=x.y.z`、`>x.y.z`、`<=x.y.z`、`<x.y.z`；`^x.y.z`；`~x.y.z`；`x.*`；`x.y.*`。操作符与版本之间不能有空格。
   - `^x.y.z` 表示 `>=x.y.z` 且 `<` 上界：major>0 时上界 `(x+1).0.0`；major==0 且 minor>0 时上界 `0.(y+1).0`；否则上界 `0.0.(z+1)`。
   - `~x.y.z` 表示 `>=x.y.z` 且 `<x.(y+1).0`。
   - `x.*` 表示 `>=x.0.0` 且 `<(x+1).0.0`；`x.y.*` 表示 `>=x.y.0` 且 `<x.(y+1).0`。
   - 直接按版本优先级比较，不做 npm 式的预发布排除。空约束、未知语法、非法版本或非法范围均抛 `ValueError`。
3. 依赖解析 `semver.resolver.resolve(requirements, registry)`：
   - `requirements` 是 `{包名: 约束串}`；`registry` 是 `{包名: [{"version": 版本串, "requires": {依赖包名: 约束串}}]}`，`requires` 可省略；版本/约束/字段非法或同一包出现重复版本时抛 `ValueError`。
   - 从根 requirements 出发，对根包及其依赖闭包中每个包选一个 registry 里的版本，使根约束和每个已选版本的 `requires` 都满足（所有指向同一包的约束都要同时满足）；每个包取满足约束的最高优先级版本；从版本约束传播迭代到稳定（测试数据保证收敛）。
   - 某包不在 registry、没有满足约束的版本、或无法收敛时抛 `ValueError`，消息里包含包名。`requirements` 为空时返回 `{}`。
   - 返回 `{包名: 版本规范串}`，包含闭包里所有选中的包。
4. CLI：两个参数分别是 registry JSON 和 requirements JSON 文件；成功时 stdout 输出一行 JSON 映射（键排序），失败时 stderr 输出错误并以退出码 2 结束；缺参数或文件/JSON 非法同样退出码 2。
