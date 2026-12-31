# 第三方致謝與授權

TCToolbox 本身以 GNU Affero General Public License v3.0（AGPL-3.0）授權釋出（見 `LICENSE`）。下列插件的設計、流程或程式碼被本專案參考：前三者以 BSD-3-Clause 授權釋出，以下附上各自的授權全文（逐字取自上游 repo 的 `LICENCE.md`）；Mogmail 以 AGPL-3.0 授權釋出，條款全文與本專案的 `LICENSE` 相同；最後的 DeepDungeonHelper 以 GPL-3.0 授權釋出，條款全文見 `LICENSES/GPL-3.0.txt`。

## PunishXIV/PandorasBox

相關模組：OpenAllCoffers、TradeAllCollectables、SaddlebagEntrustDuplicates、GlamourStoreDuplicateGuard、AutoJoinPartyFinder、ChatCoordsOpenMap、FateLevelSync、AutoConstantlyClick。這些模組的設計參考了這個插件。

```text
BSD 3-Clause License

Copyright (c) 2023, Puni.sh

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Jaksuhn/ffxiv-bundleoftweaks（Automaton）

相關模組：AutoMerge、CurrencyCapAlert、ClickToMove、FlagCommands、ARSwitcher、AchievementProgressTracker、LoginCommands、DutyAnnounce、RepairAllContainers、LetterCollectAll。這些模組的設計參考了這個插件。

```text
BSD 3-Clause License

Copyright (c) 2023, Puni.sh

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## PunishXIV/AutoRetainer

相關模組：FcActionAutoUse。該模組的流程參考了這個插件。

```text
BSD 3-Clause License

Copyright (c) 2023, Puni.sh

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Nexaii/Mogmail

來源：https://github.com/Nexaii/Mogmail （commit `0aaeedfbec98240fa16b8198391bdb02b3a6d7a3`），作者 Nexaii（插件清單作者欄 Nexai）。授權：GNU Affero General Public License v3.0，條款全文見本專案的 `LICENSE`（與上游 `LICENSE` 逐字相同）。

相關模組：LetterCollectAll（「全部標已讀」）、RegistrableItemUse（「登錄道具一鍵使用」）。**部分移植、已修改**：參考其「逐封開信標已讀」與「依 ItemAction 類型分類、逐件使用登錄類道具、等待前一件完成、失敗退避後跳過」的設計與流程，依台服重寫——標已讀改走遊戲信件清單的介面事件（不呼叫上游自掃特徵碼的函式）、分類與「已登錄」判斷改從遊戲資料表與遊戲自己的解鎖狀態讀取（不寫死英文道具名或國際服道具編號）、確認框改照本專案規則處理（先請 YesAlready 讓開、核對內容才按）。上游的刪信、信件封存、IPC 與贊助連結未移植。

## imztm123/DeepDungeonHelper

來源：https://github.com/ffxiv-tc-port/DeepDungeonHelper （commit `028896e`，fork 自 https://github.com/imztm123/DeepDungeonHelper ），修改者 LeftEarbud，基於 https://github.com/transparent-duck/NewFolder3 。上游 README 註明原專案的版權持有人與年份待確認，此處照實保留、不自行填寫。授權：GNU General Public License v3.0，條款全文見 `LICENSES/GPL-3.0.txt`（取自上游 `LICENSE`）；依 GPL-3.0 第 13 條與本專案的 AGPL-3.0 程式碼結合。

相關檔案：`TCToolbox/Core/PositionPacketAdjust.cs`、`TCToolbox/Modules/DeepDungeonHeightOffset.cs`。**部分移植、已修改（2027-01-01）**：取用其位置更新封包的高度改寫、送封包函式與封包編號的特徵碼；改為只做手動偏移，限深層迷宮、單人、非首領層，特徵碼有歧義就不動作，並收緊座標合理性檢查。上游的自動偏移、動態偏移與同步微動未移植。
