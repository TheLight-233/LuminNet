# 候选包与 NuGet 可信发布

## 本地验证

安装 .NET 11 SDK、.NET 8/9/10/11 运行时与 PowerShell 7。命令会创建指定目录，重新构建并验证两份包及其符号包。

```powershell
pwsh -File eng/release.ps1 -Output artifacts/release-candidate
```

候选默认读取 `eng/Versions.props` 中的版本。手动验证可用 `-Version` 指定候选，用 `-BaselineVersion` 指定已在 nuget.org 发布的 API 兼容基线。首次发布完成后可设置仓库变量 `NUGET_BASELINE_VERSION`，让后续 PR 和标签自动使用该基线。运行时包还验证各 TFM 之间的公共 API 兼容性。由于运行时严格依赖预发布的序列化器，NuGet 的预发布依赖规则会作为错误处理，发行版本保留 RC 标记。

`packages/` 存放运行时与工具包和对应符号。脚本检查各 TFM 的 DLL、包内 KCP SHA-256、工具包分析器布局及 Portable PDB 的 Source Link 提交。隔离缓存和 NuGet 源映射保证消费测试取用候选资产。测试用生成的方法完成 TCP 和 KCP RPC，在 .NET Standard 2.1 编译消费端，并用负向 fixture 验证安装后的生成器诊断。产物含 `SHA256SUMS` 和 `release-manifest.json`。

## 发布

1. 在 GitHub 原仓库配置 `nuget` Environment，并为其设置版本标签与审批规则。配置 `NUGET_USER` 变量为具有两个包发布权限的 nuget.org 用户名。
2. 在该 NuGet 账号配置 Trusted Publishing。使用 owner `TheLight-233`、repo `LuminNet`、workflow `release.yml` 与 environment `nuget`。为两个包 ID 配置允许发布新包和后续版本的范围。
3. 确认 main 中的版本和更新记录一致后，对 main 可达的提交创建与版本完全一致的标签，例如 `v2.0.0-rc.1`。PR 和手动触发都会验证候选包。原仓库的版本标签触发发布作业。
4. 发布作业下载同次运行验证过的唯一候选 artifact，复核标签、提交和四个包的 SHA-256，再申请短时 OIDC 凭据上传包与符号。失败后可重跑同次工作流。NuGet 一旦接受某个 ID 和版本，其内容固定。

参照 [NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) 配置外部权限。
