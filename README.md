# DougaDivider

Markdownの分割指示ファイルを読み取り、動画を区間ごとに分割して出力するCLIツールです。

## 要件

- .NET SDK 11
- ffmpeg
	- 次のいずれかで利用可能にしてください
	- アプリ実行ファイルと同じフォルダに `ffmpeg.exe` を置く
	- PATH に `ffmpeg.exe` を追加する
	- `--ffmpeg-path` で明示指定する
	- 既定の検出順: `--ffmpeg-path` > exe 隣の `ffmpeg.exe` > PATH 上の `ffmpeg.exe` > `ffmpeg` コマンド実行

## 実行方法

```powershell
dotnet run --project src/DougaDivider/DougaDivider/DougaDivider.csproj -- "C:/path/to/movie.mp4" "C:/path/to/split.md"
```

```powershell
dotnet run --project src/DougaDivider/DougaDivider/DougaDivider.csproj -- --ffmpeg-path "C:/tools/ffmpeg.exe" "C:/path/to/movie.mp4" "C:/path/to/split.md"
```

```powershell
dotnet run --project src/DougaDivider/DougaDivider/DougaDivider.csproj -- --max-concurrency 2 "C:/path/to/movie.mp4" "C:/path/to/split.md"
```

publish した exe を直接実行する例:

```powershell
./RkDougaDivider.exe "C:/path/to/movie.mp4" "C:/path/to/split.md"
```

exe の隣に `ffmpeg.exe` を置いていれば、そのまま検出します。

## publish

Windows 向けに exe を出力する例:

```powershell
dotnet publish src/DougaDivider/DougaDivider/DougaDivider.csproj -c Release -r win-x64 --self-contained false
```

self-contained で配布する例:

```powershell
dotnet publish src/DougaDivider/DougaDivider/DougaDivider.csproj -c Release -r win-x64 --self-contained true
```

出力先の例:

```text
src/DougaDivider/DougaDivider/bin/Release/net11.0/win-x64/publish/
```

このフォルダ内の `RkDougaDivider.exe` を実行します。

`--ffmpeg-path` を使わない場合は、同じ publish フォルダに `ffmpeg.exe` を置いてください。

`--self-contained true` の場合は .NET ランタイム未導入の Windows 環境でも実行できますが、配布サイズは大きくなります。

引数:

1. 元動画ファイルパス
2. 分割指示ファイルパス

オプション:

- `-f`, `--ffmpeg-path <PATH>`: `ffmpeg.exe` のパスを明示指定
- `--max-concurrency <N>`: 分割セグメントの同時処理数を指定 (`1..2`)
- `-h`, `--help`: ヘルプ表示

`--max-concurrency` 未指定時は `1` で実行します。

## 分割指示ファイル形式

Markdown表のうち、以下の形式の行を読み取ります。

```text
| 1 | 00:00:00 - 00:01:52 | タイトル |
```

仕様:

- 時刻は `hh:mm:ss`
- 各行は `開始 < 終了`
- 前行の終了時刻と次行の開始時刻は一致 (隙間なし)

## 出力仕様

- 出力先フォルダ: 元動画と同じ階層に、元動画ファイル名 (拡張子なし) のフォルダを作成
- 出力ファイル名: `元動画ファイル名shXX.mp4`
	- `XX` は分割指示ファイルの番号列の文字列をそのまま使用

## エンコード設定

分割時は再エンコードを行います (MP4向け高画質設定)。

- Video: `libx264 -preset medium -crf 16 -pix_fmt yuv420p`
- Audio: `aac -b:a 256k`
- MP4最適化: `-movflags +faststart`

## 並行処理

- 分割処理は並行実行されます。
- 同時実行数は最大 2 です。
- 1つのセグメントで失敗すると即時停止します。
- 高負荷環境では `--max-concurrency` を小さくしてください。

## 実行ログ

- 各セグメントの開始時に、セグメント番号・切り出し範囲・出力先を表示します。
- 各セグメントの終了時に、成功/失敗と処理時間を表示します。
- 可能な場合は ffmpeg の進捗イベントから 1 秒ごとに途中経過を表示します。
	- 表示内容: 進捗率、経過時間、セグメント総時間、進捗ステート