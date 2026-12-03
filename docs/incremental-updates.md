# GitHub 增量更新

MaaShiningNikki 在完整安装包生成后运行 `tools/ci/build_incremental_updates.py`，读取最近三个已发布版本的文件清单。历史版本没有清单时，发布脚本会下载一次旧安装包并生成清单。这里比较的是最终安装包里的文件，包含生成的 interface.json、Python 环境、原生库、资源和 Agent。

按相对路径比较 SHA-256、Unix 权限和符号链接目标：新增或改变的文件进入增量 ZIP；旧版存在而新版没有的文件进入删除清单；未改变的文件不进入增量 ZIP。单个文件发生变化时下载该文件的全部内容，没有做文件内部的二进制差分。配置、日志、临时文件、用户数据库和备份不参与更新。

发布附件包括完整 ZIP、每个平台的文件清单、增量 ZIP、`update-index.json` 和重新计算的 `checksums.sha256`。增量 ZIP 包含完整目标清单、基准清单、改动文件和删除清单。只有增量包小于完整包时才发布；历史版本无法读取时仍发布完整包。

新版 MFAAvalonia 按完整包附件名和本地资源版本查询增量索引。下载后检查包 SHA-256、文件 SHA-256、平台和本地基准；本地文件被修改、版本没有对应增量包或增量包损坏时自动下载完整包。未采用该发布流程的仓库继续使用完整包，MirrorChyan 的旧 changes.json 格式也仍可安装。

安装由独立 MFAUpdater 完成：主程序退出后，备份受影响的文件并记录恢复日志，替换改动文件、删除过期文件，再校验目标文件和 python-dependencies.json 中每个依赖的实际 METADATA。存在两个版本的 maafw 元数据也视为失败。成功后重启；失败时恢复原文件及版本信息，再启动旧程序。更新被强制中断后，下次启动先恢复，随后加载主程序依赖。

带 Python 环境的资源包拥有 MaaFramework 原生库和 Python maafw 的配套关系。界面单独更新保留这组依赖；这种安装也不允许单独更新原生 MaaFramework，应通过资源包更新。完整包更新会清理旧安装清单中的废弃文件和额外的旧 Python 依赖元数据；没有历史清单时不会猜测并删除其他文件。

## 发布顺序

1. 先发布包含新版客户端和 MFAUpdater 的 MFAAvalonia 版本，同步递增 `RootViewModel.Version` 并创建更高的发布 tag。Release/Test 工作流现在都会将独立更新器发布到桌面包中。
2. 再运行 MaaShiningNikki 的发布工作流，让它取得新版界面并自动生成增量附件。
3. 旧客户端首次迁移仍下载完整包；迁移到新版客户端后，后续版本才会优先使用增量包。首次安装、修复和没有匹配基准的版本继续使用完整包。

正式发布仍通过 GitHub Actions。跨平台安装、签名、真实安装目录的进程退出与重启需要发布测试验证，源码构建和离线测试不能证明这些结果。成功安装的备份暂时保留在更新会话目录，恢复日志提交后会清除。

## 本地验证

在 MFAAvalonia 仓库运行：

```powershell
dotnet run --project tests/Updates.SmokeTests/Updates.SmokeTests.csproj
python -B -m unittest tools.updates.test_incremental_updates -v
python -B -m tools.updates.verify_contract
```

`verify_contract` 使用 Python 生成真实增量 ZIP，再交给 C# 安装事务，验证新增、替换、删除、未变化文件及 native/Python 配套更新。在 MaaShiningNikki 仓库可运行 `python -B -m unittest tools.test_incremental_updates -v` 验证发布脚本。

独立更新器的详细日志位于更新会话下的 `updater/logs/updater_log.txt`；资源更新会话通常在安装目录的 `temp/temp_res/update-*` 下。安装目录不可写时客户端会使用既有的独立临时目录策略。
