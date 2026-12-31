# 앱 아이콘 (모니터 + 게임패드)

`src/PCBangSetup.App/icon.ico` 의 원본입니다. CloudVault 아이콘과 같은 양식(둥근 타일, 흰 그림, 타일 색 속그림)이고 타일은 이 앱의 초록 `#087f74` 입니다.

- `icon.svg` — 40·48·64·128·256. 앱 왼쪽 위의 그림(`MainWindow.xaml`)도 같은 모양입니다.
- `icon-32.svg` — 24·32 용, `icon-16.svg` — 16·20 용으로 다듬은 그림.
- `jobs.json` — 크기마다 어느 그림을 쓰는지.

다시 만들기 (Edge 와 Windows PowerShell 필요):
1. 빈 폴더 `W` 를 만들고 SVG 세 개를 `W\src\` 에 복사합니다.
2. `node render.mjs W jobs.json`
3. `powershell -File crop.ps1 -dir W`
4. `powershell -File make-ico.ps1 -out ..\..\src\PCBangSetup.App\icon.ico -pngs "16=W\out\s16.png;20=W\out\s20.png;24=…;256=W\out\s256.png"`
