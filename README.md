# Tide

コードネーム: **Seastrap**

> **注意: このリポジトリは、ほぼ seasea 本人専用です。**
>
> - フォークしないでください
> - 勝手に clone しないでください
> - 勝手にダウンロードしないでください
> - 勝手にビルド・使用・再配布しないでください
> - コードの流用・改変・公開もしないでください
>
> 公開リポジトリになっているのは GitHub Actions の都合によるもので、他の人が使うことを想定していません。利用したい場合は、事前に seasea の許可を取ってください。

Tide は、Roblox 用ブートストラッパー [Corestrap](https://github.com/selvoxel/corestrap)（旧 Bloxstrap）をベースにした、個人用のフォークです。Corestrap の機能を引き継ぎつつ、製品名や配布元情報を Tide 用に差し替え、本家サーバーへのログ・統計送信（テレメトリ）を無効化しています。

## セキュリティ

Tide はセキュリティを最優先に設計されています。アカウントの Cookie は TPM / DPAPI で暗号化して保存し、外部に送信することはありません。

## クレジット

- オリジナル: Bloxstrap / Corestrap — pizzaboxer および Selvoxel Software
- 本フォーク: seasea1010

## ライセンス

Tide 自身のコード・ブランド・バイナリは **Copyright (c) 2026 seasea1019. All Rights Reserved.** です（プロプライエタリ）。
土台である Corestrap / Bloxstrap 由来の部分は MIT ライセンスのままで、その表記は [LICENSE](LICENSE) に保持しています。
UI ライブラリとして同梱している Wpf.Ui（`wpfui/`）は lepoco による MIT ライセンスの成果物で、ライセンスは `wpfui/LICENSE` に保持しています。

## 注意

Tide は非公式の個人プロジェクトであり、Roblox Corporation とは一切関係ありません。
