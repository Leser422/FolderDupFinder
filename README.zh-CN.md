# FolderDupFinder

[![Release](https://img.shields.io/github/v/release/Leser422/FolderDupFinder)](https://github.com/Leser422/FolderDupFinder/releases/latest)
[![License](https://img.shields.io/github/license/Leser422/FolderDupFinder)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows-0078D4)

[English](README.md) | **简体中文**

FolderDupFinder 是一款免安装的 Windows 工具，按内容查找两个文件夹之间的重复文件，与文件名和存放位置无关。

![FolderDupFinder 界面截图](docs/screenshot.zh-CN.png)

## 功能

- 基于 SHA-256 的内容比较
- 分别列出仅 A 有、仅 B 有和两边都有的文件
- 批量勾选：保留其中一边，或每组保留文件名最短、修改时间最早或最新的文件
- 将重复文件放入回收站，或移动到其他位置并保留目录结构
- 清理空文件夹
- 支持在单个文件夹内查找重复文件
- 针对固态硬盘和机械硬盘优化读取方式
- 导出 CSV 报告
- 中英文界面

## 安装

从 [Releases](https://github.com/Leser422/FolderDupFinder/releases/latest) 下载 `FolderDupFinder.exe`，直接运行，无需安装。

**系统要求**：Windows 10 或 11，.NET Framework 4.8

## 使用

1. 选择文件夹 A 和 B，或将它们拖入窗口。B 留空时仅在 A 内查找。
2. 点击 **开始对比**。
3. 勾选要处理的文件，列表上方的按钮可批量勾选。
4. 点击 **删除勾选的文件…** 或 **移到别处…**，然后确认。

界面默认为英文，点击右上角的 **中文** 按钮切换语言。

## 工作原理

程序先按大小对文件分组，大小唯一的文件不会被读取。大小相同的大文件先抽样比较，尽早排除内容不同的文件。其余文件完整读取，以 SHA-256 哈希值判断内容是否相同。

## 安全性

- 每组重复文件至少保留一个。
- 对比后发生变化的文件会被跳过。
- 文件会放入回收站；没有回收站的位置需单独确认，才会永久删除。
- 硬链接不视为重复文件；不跟随符号链接和目录联接。

## 构建

```
build.cmd
```

脚本使用 .NET Framework 自带的 C# 编译器，无需安装 Visual Studio。

## 作者

- 想法和功能设计：[Leser422](https://github.com/Leser422)
- 代码：Claude Opus 5.6

## 许可证

[MIT](LICENSE)
