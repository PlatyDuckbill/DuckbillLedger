# DuckbillLedger 대표 아이콘

2026-12-31. 크게 펼친 장부 앞에서 오리너구리가 금화를 쌓는 투명 아이콘이다. 다른 Duckbill 아이콘처럼 물건을 크게, 오리너구리를 작게 두었다. 왼쪽 면의 초록 줄은 들어온 길, 오른쪽 면의 붉은 줄은 나간 길을 뜻한다. 여러 시안을 비교해 사용자가 골랐다. 글자·숫자·배경 타일은 넣지 않았고 게임 그림도 쓰지 않았다.

- `duckbillledger-icon.png`: 적용용 512×512 RGBA 투명 PNG.
- `source/duckbillledger-icon.svg`: 채택한 그림의 원본. 옆에 있는 `mascot-standing.png`를 불러온다.
- `source/duckbillledger-icon-master.png`: SVG를 그대로 그린 1254×1254 PNG.
- `source/duckbillledger-icon-alt-*`: 쓰지 않은 시안. 공개 저장소에는 넣지 않는다.
- `source/previews/`: 128·64·40px 축소본.

## 다시 만들기

PowerShell 7과 Edge만 있으면 된다. 프로젝트 폴더에서 실행한다.

```powershell
./assets/source/render-icon.ps1 -Svg ./assets/source/duckbillledger-icon.svg -OutDir <임시 폴더> -Name duckbillledger-icon
```

임시 폴더에 생긴 `duckbillledger-icon-512.png`를 `assets/duckbillledger-icon.png`로 복사한다. 그림 경계(alpha>16)에 맞춰 자르고 긴 변에 7% 여백을 두며 System.Drawing HighQualityBicubic으로 줄인다. Edge는 임시 프로필로 띄우고 끝나면 프로필을 지운다.

캐릭터를 다시 오릴 때만 `./assets/source/cut-all.ps1`을 실행한다. 이 폴더 옆에 DuckbillBattleTrace와 DuckbillDock이 있어야 한다.

## 가져온 부분

- 채택한 그림의 오리너구리: `DuckbillBattleTrace/assets/source/duckbillbattletrace-icon-master.png`에서 오렸다. 얼굴·팔·손·발은 그대로 두고, 크기를 줄여 살짝 기울이고 윤곽선을 조금 굵게 했다.
- 쓰지 않은 시안의 내다보는 오리너구리: `DuckbillDock/assets/source/duckbilldock-icon-master.png`에서 오렸다. 노란 빛이 묻은 오른발은 왼발을 뒤집어 덮었고, 배와 옆구리의 빛도 같은 색으로 덮었다.
- 채택한 그림에서 장부, 금화, 바닥 그림자는 새로 그렸다. 색과 선 굵기는 BattleTrace 아이콘에 맞췄다.

두 원본은 같은 제작자의 그림이며 읽기만 했다. 새 그림을 만드는 데 image_gen은 쓰지 않았다.
