# 새 독서 인증 앱 (.NET 10)

기능과 개발 순서는 [docs/features.md](../docs/features.md)에 있다. 아직 배포하지 않았고 대시보드 화면도 없다.

- `src/ExtensiveReading.Core`: 날짜와 주차, 집계, 휴독권, 정산, 벌금 장부. 외부 의존이 없다.
- `src/ExtensiveReading.Data`: Firestore 저장. 기존 `users`, `cert_events`는 읽기만 한다.
- `src/ExtensiveReading.Web`: 주간 정산 실행, 그룹 메시지, "냈어요" 버튼 처리
- `tests/ExtensiveReading.Tests`: `Fixtures/typescript-parity.json`은 기존 TypeScript 코드를 실행해 만든 비교용 데이터다.

## 설정

환경 변수로 넣는다. `DASHBOARD_URL`만 선택이고, 없으면 "내 내역 보기" 버튼이 빠진다.

| 이름 | 용도 |
|---|---|
| `GOOGLE_CLOUD_PROJECT` | Firestore 프로젝트 ID |
| `TELEGRAM_GROUP_CHAT_ID` | 모임 그룹 ID |
| `TELEGRAM_BOT_TOKEN` | 봇 토큰 |
| `TELEGRAM_WEBHOOK_SECRET_TOKEN` | 웹훅 요청이 텔레그램에서 왔는지 확인 |
| `JOB_TOKEN` | GitHub Actions가 정산을 실행할 때 쓰는 토큰 |
| `DASHBOARD_URL` | 미니 앱 주소 (`https://t.me/...`) |

## 주소

- `POST /jobs/weekly-settlement`: 지난주를 정산하고 그룹에 올린다. `?week=2027-01-11`로 놓친 주차를 지정할 수 있다. 여러 번 실행해도 벌금과 메시지는 한 번만 생긴다.
- `POST /telegram/webhook`: "냈어요" 버튼을 처리한다. 인증 사진과 멤버 등록은 아직 기존 Firebase 함수가 한다.
- `GET /health`

## 테스트

```bash
./test.sh       # 전체. Firestore 에뮬레이터를 켜고 끝나면 끈다 (gcloud, Java 필요)
dotnet test     # 에뮬레이터가 필요한 테스트는 건너뛴다
```
