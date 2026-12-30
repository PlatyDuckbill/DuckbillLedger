# 형제 프로젝트의 원본 그림에서 캐릭터만 다시 오려 이 폴더의 mascot-*.png를 만든다. 원본은 읽기만 한다.
$ErrorActionPreference='Stop'
$projects=(Resolve-Path "$PSScriptRoot/../../..").Path
$standing="$projects/DuckbillBattleTrace/assets/source/duckbillbattletrace-icon-master.png"
$peeking="$projects/DuckbillDock/assets/source/duckbilldock-icon-master.png"
$cut="$PSScriptRoot/cut-mascot.ps1"
& $cut -Src $standing -Out "$PSScriptRoot/mascot-standing.png" -Fence '790.8,449.7 774.7,461 700,470 610,560 600,650 575,664 562.5,665.8 556,664 551,663.5 545,664.5 540,667 531,674 524.5,680 521,685 519.2,691 520.5,698 523.7,704 523,712.5 525.5,722 531,731 542.5,741 557.5,749.5 555,770 600,840 615,980 642.4,995.6 636,1002 631.5,1008 630,1013 625,1070 1060,1070 1240,900 1230,740 1060,720 1080,420 800,400'
& $cut -Src $peeking -Out "$PSScriptRoot/mascot-peeking.png" -SeedMaxY 480 -Fence '590,150 1000,150 1022,300 1022,385 1080,340 1230,340 1230,480 1150,572 600,572'
& $cut -Src $peeking -Out "$PSScriptRoot/mascot-peeking-paw.png" -Fence '692.5,511 680,513 667,518 653,527 645,538 641.5,548 640.2,560 641.9,570 648,580.6 655,587 666,589 677.5,586 683,592 695,595 706,592 714,585 725,589 735,586 743.7,576 748.5,562 748,549 742,536 731,524 718.5,515.5 705,511.8'
