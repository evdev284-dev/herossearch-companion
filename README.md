# HerosSearch 밴픽 도우미 (Draft Companion)

> English below.

히어로즈 오브 더 스톰 밴픽 화면을 읽어, [HerosSearch](https://hots.herossearch.com) 가 리플레이로 모은 통계를 바탕으로 픽 추천을 보여 주는 Windows 프로그램입니다.

- 내려받기 · 바뀐 점: https://hots.herossearch.com/companion
- 사이트의 소스 보기 페이지(https://hots.herossearch.com/companion/source)와 같은 파일입니다.

## 하는 일과 하지 않는 일

- 게임 창만 캡처해 밴픽 칸의 초상을 그림 대조로 읽습니다. 게임 밖의 다른 화면은 보지 않습니다.
- 추천 자료(통계 묶음)는 사이트가 서명해서 내려 주며, 앱은 서명이 맞을 때만 씁니다(`ManifestKey.cs` · `ContentStore.cs`). 자료 자체는 이 저장소에 없습니다.
- 게임 클라이언트를 건드리거나 입력을 대신하지 않습니다.

## 구성

| 경로 | 내용 |
|---|---|
| `BDraftCompanion/` | 앱 코드(C#, .NET 10, WebView2) |
| `b_draft_tool.html` | 추천 화면 틀 |
| `build.py` | 자료를 묶고 exe를 만드는 빌드 스크립트(운영자 환경 기준) |

그림 대조용 기준 이미지와 추천 자료는 공개하지 않으므로, 이 저장소만으로는 배포판과 같은 exe를 만들 수 없습니다.

## 건의 · 문제 신고

앱 안의 건의함이나 이 저장소의 Issues를 이용해 주십시오.

---

# HerosSearch Draft Companion

A Windows app that reads the Heroes of the Storm draft screen and shows pick suggestions based on statistics that [HerosSearch](https://hots.herossearch.com) builds from uploaded replays.

- Download and changelog: https://hots.herossearch.com/companion
- It captures only the game window and matches portraits by image comparison; it does not read other screens or send input to the game.
- Recommendation data is signed and served by the site; the app uses it only when the signature checks out. The data and the reference images are not in this repository.
