# StructaDoc

[产品边界](README.md#product-boundary) · [决策与规格](docs/README.md) · [安全原则](README.md#security-principles)

## 工作原则

- **先调查，再判断。** 提出业务结论或方案前，查阅相关文档、代码和测试，区分已确认的事实、推断和新增建议。
- **尊重现有业务。** 优先复用已有能力，保留需求范围外的行为，避免凭假设增加场景和复杂度。
- **自主作出工程决策。** 授权范围内能通过调查、验证和工程判断解决的问题自行处理。仅在有实质性业务取舍或缺少必要授权时请用户决策。
- **对交付结果负责。** 按验收要求验证并[核对文档影响](docs/README.md#文档影响与验证)。发现问题就定位、修复并复验，直到达标或遇到明确阻碍。如实说明遗留问题和未验证范围。

## 项目约定

项目文档、Issue 和 PR 的标题与正文、评论、评审、讨论和提交说明均用中文。保留代码标识符、命令、协议字段、日志和引用原文。

- 扩展产品边界前须取得用户确认并新增 ADR。非归档操作限于已批准范围。
- 解析器通过 Provider 接入，[公开结果](docs/specifications/canonical-document-model.md)与供应商无关，不暴露内部存储引用。破坏兼容性时升级 API 主版本。
- 原件与转换产物分开保存，保持[解析生命周期契约](docs/specifications/parse-job-lifecycle.md)。数据库迁移须可重复、可审查，禁止启动时临时执行 DDL。
- 隔离浏览器会话与 API 凭据。仅管理员可配置 Provider，凭据加密存储，主密钥从外部注入。密钥和私有样本不得进入仓库或日志。
- PR 标题保留 Conventional Commits 类型前缀。通过必需检查后，以 squash 方式合并 PR 到 `main`，禁止直接提交或绕过分支保护。

## 验证

行为变化和缺陷修复补充[自动化测试](docs/development/continuous-integration.md)。在[所有支持的数据库](docs/development/database-support.md)上验证一致的持久化和生命周期契约。
