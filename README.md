# XivWorldGrouping

FFXIV 国服跨服界面大区分组 ACT 插件。

![image](./public/after.png)

## 原理

拦截游戏资源加载，在内存中改写 `World.exd` 的 `DataCenter` 与 `LogicalDataCenter` 字段以恢复原大区分组，不修改游戏文件。

## 使用

从 [Releases](https://github.com/Souma-Sumire/XivWorldGrouping/releases) 下载解压，先启动 ACT 并加载 `XivWorldGrouping.dll`，再启动游戏。

## 警告

可能产生未知副作用。
