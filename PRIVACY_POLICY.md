# 개인정보 처리방침 (Privacy Policy) — Stream Privacy Blur

최종 업데이트: 2026-12-30

**Stream Privacy Blur**는 인터넷 방송 진행 중 스트리머의 개인정보가 의도치 않게 화면에 노출되는 것을 방지하기 위해 설계된 프라이버시 보호 확장 프로그램입니다.

## 1. 개인정보 수집 및 외부 전송 여부
- 본 확장 프로그램은 **어떠한 개인정보, 검색 기록, 방문 기록, 입력 내용, 위치 정보, 화면 데이터도 외부 서버로 수집·저장·전송하지 않습니다.**
- 모든 민감 정보 감지(검색창, 위치 정보, 배송지, 전화번호, IP 주소, 이메일, 계좌번호, 사용자 보호 키워드) 및 마스킹 처리는 **100% 사용자 PC의 로컬 환경 내부에서만** 실행됩니다.

## 2. 로컬 통신(`http://127.0.0.1:19848`) 사용 목적
- 사용자가 선택적으로 PC용 동반 에이전트(`Stream Privacy Blur Agent` + OBS Lua 필터)를 함께 실행하는 경우, 내 모니터에서는 원본을 그대로 보고 OBS 방송 송출 화면에만 블러를 적용하기 위해 **동일 PC 내부 루프백(`127.0.0.1:19848`)**으로 화면의 블러 사각형 좌표(숫자 좌표)만 전달합니다.
- 이 통신은 외부 인터넷으로 나가지 않으며, 에이전트가 설치되어 있지 않은 경우 자동으로 브라우저 단독 모드로 동작합니다.

## 3. 권한 사용 목적
- `tabs`: 현재 활성 탭의 URL이 민감 페이지(`chrome://history`, `edge://history`, 웹 메일, 결제/주문서, 방송 대시보드 등)인지 로컬에서 판별하기 위해 사용합니다.
- `storage`: 사용자가 설정한 기능 ON/OFF, 보호 키워드, 예외(제외) 사이트 목록을 브라우저 로컬 저장소(`chrome.storage.local`)에 저장하기 위해 사용합니다.
- `http://*/*`, `https://*/*` (Content Script): 유튜브·네이버·구글 검색창, 위치·날씨·배송지 영역, 결제 입력 폼 및 민감 텍스트의 화면 좌표를 로컬에서 계산하고 보호하기 위해 사용합니다.
- `http://127.0.0.1:19848/*`: 동일 PC 내 OBS 연동 에이전트로 블러 좌표만 전달하기 위해 사용합니다.

## 4. 제3자 제공
- 수집하는 데이터가 없으므로 제3자에게 제공, 판매, 공유하는 정보는 일절 존재하지 않습니다.

---

# Privacy Policy (English Summary)

**Stream Privacy Blur** processes all data **100% locally on the user's device**.
- We do **not** collect, store, transmit, or sell any browsing history, search queries, personal identifiers, location data, or page content to any external server.
- Optional communication with `http://127.0.0.1:19848` stays strictly on the local machine (loopback) solely to pass numeric blur rectangle coordinates to the user's local OBS companion agent.
- All user preferences (toggles, protected keywords, excluded sites) are stored exclusively in `chrome.storage.local`.
