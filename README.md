# pdf-present

PDF、ホワイトボード、手書き描画、下書き送出を組み合わせた、Windows・iPad・顧客表示の3画面プレゼンテーションツールです。

## 画面

- `pdf-present.html` — Windows操作・編集画面
- `remote.html` — iPad操作画面
- `display.html` — 受講生・顧客向け表示画面

## 起動

Node.jsをインストールした環境で実行します。

```powershell
node server.js
```

起動後、次のURLを開きます。

- Windows操作画面: `http://localhost:8787/pdf-present.html`
- 顧客表示画面: `http://localhost:8787/display.html`
- iPad画面: 起動時に表示されるLAN内URLの `remote.html`

## Windows実行ファイルの作成

```powershell
npx --yes @yao-pkg/pkg . --target node22-win-x64 --output server.exe
```

生成した実行ファイルはGit管理対象外です。

詳しい操作と内部仕様は [設計書.md](./設計書.md) を参照してください。
