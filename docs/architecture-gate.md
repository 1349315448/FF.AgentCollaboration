# 增量架构检查

从仓库根目录执行 `python -B scripts/architecture_gate.py --base HEAD`。检查指定 Git 树到当前工作区（含暂存、未暂存和未忽略新文件），在已提交分支上把 HEAD 换成合并基线。只读源码和 Git 对象，无安装、构建、静态同步、索引写入或网络。返回 0 表示无阻断，1 表示新增阻断。单条规则临时改为警告可附加 `--warn D-io`，不改变其他规则。复验样例用 `python -B tests/check_architecture_gate.py`。

- D-edge、D-framework、D-io 检查工作台 Domain 的跨层命名空间、常见框架、进程、网络、文件与 SQL。P-sql、P-bypass、P-write、P-guard 检查 Presentation 直接 SQL 和底层调用、显式绕过、缺少守卫的新写路由和已有路由失去守卫。识别常见链式、路由组和函数内守卫。
- I-edge 和 E-edge 分别检查基础设施与引擎层对应用层、接入层的新增逆向依赖。检查命名空间、别名和类型名，分部类按整个目录识别。移动文件后应同时核对旧引用及测试夹具。
- runtime 拦截新增 runtime JS。event 要求工作台内部 `ff:*` 零派发，补登记也不能放行。只保留[事件表](events.md)列出的外部门禁 `client.js` 单次 `ff:portal-resync` 派发。空登记、挪至其他路径或增加次数均会拦截。`python -B tests/check_architecture_gate.py` 验证正反例。
- size 警告新越过 500 行的文件，css 以源码类名词项提示疑似未使用选择器，color 和 shadow 提示新硬编码。警告不影响退出码。
- 检查范围为上述路径。静态词法检查不能判定动态拼接、反射、权限语义、跨文件别名或运行时动态 CSS。路由组及 SQL 字面量误报按规则单独评审，不能以检查通过替代权限测试。
