# 새 독서 인증 앱 (.NET 10)

기능과 개발 순서는 [docs/features.md](../docs/features.md)에 있다. `extensive-reading-dev`에 배포했고 운영 프로젝트에는 아직 배포하지 않았다.

- `src/ExtensiveReading.Core`: 날짜와 주차, 집계, 휴독권, 정산, 벌금 장부. 외부 의존이 없다.
- `src/ExtensiveReading.Data`: Firestore 저장. `users`와 `cert_events`는 기존 TypeScript 코드와 형식이 같다.
- `src/ExtensiveReading.Web`: 주간 정산 실행, 그룹 메시지, 인증 사진 처리, 멤버 대시보드(텔레그램 미니 앱)
- `tests/ExtensiveReading.Tests`: `Fixtures/typescript-parity.json`은 기존 TypeScript 코드를 실행해 만든 비교용 데이터다.

## 내 컴퓨터에서 보기

```bash
./dev.sh        # http://localhost:5227/dev 에서 샘플 멤버를 골라 본다
```

Firestore 에뮬레이터와 샘플 데이터만 쓴다. 실제 DB와 텔레그램에는 연결하지 않는다. `./dev.sh --telegram`으로 켜면 화면에서 한 납부 알림, 납부 확인, 휴독 신청을 user-secrets에 넣은 dev 그룹에 올린다. 샘플 멤버 "책읽는곰"이 운영자다. 운영 봇의 토큰을 넣지 않는다. 텔레그램 없이 로그인하는 `/dev` 주소는 이때만 있고 배포한 앱에는 없다.

## 설정

- **내 컴퓨터:** 공개해도 되는 가짜 값은 `appsettings.Development.json`에 있다. dev 봇 토큰과 그룹 ID는 user-secrets에 넣는다. `--telegram`으로 켤 때만 쓰고, 그냥 켜면 실행 프로필(`launchSettings.json`)의 가짜 값이 이를 덮어써서 메시지가 나가지 않는다.

  ```bash
  cd src/ExtensiveReading.Web
  dotnet user-secrets set TELEGRAM_BOT_TOKEN "dev 봇 토큰"
  dotnet user-secrets set TELEGRAM_GROUP_CHAT_ID "dev 그룹 ID"
  ```

- **IDE에서 디버깅:** 에뮬레이터를 먼저 켜고(`gcloud emulators firestore start --host-port=127.0.0.1:8085`) `sample`이나 `telegram` 프로필로 실행한다.
- **Cloud Run:** 환경 변수와 Secret Manager로 넣는다.

 `DASHBOARD_URL`과 `OPERATOR_IDS`는 선택이다. `DASHBOARD_URL`이 없으면 정산 메시지에 버튼이 없다.

| 이름 | 용도 |
|---|---|
| `GOOGLE_CLOUD_PROJECT` | Firestore 프로젝트 ID |
| `TELEGRAM_GROUP_CHAT_ID` | 모임 그룹 ID |
| `TELEGRAM_BOT_TOKEN` | 봇 토큰 |
| `TELEGRAM_WEBHOOK_SECRET_TOKEN` | 웹훅 요청이 텔레그램에서 왔는지 확인 |
| `JOB_TOKEN` | GitHub Actions가 정산을 실행할 때 쓰는 토큰 |
| `OPERATOR_IDS` | 첫 운영자의 텔레그램 ID. 여러 명이면 쉼표로 구분한다. 다른 운영자는 화면에서 추가한다 |
| `TELEGRAM_LOGIN_SECRET` | 선택. BotFather의 Login Widget에서 받은 Client Secret. 있으면 일반 브라우저에서 "Sign in with Telegram"을 쓸 수 있다. BotFather에 `https://<앱 주소>/auth/callback`을 등록한다 |
| `MEMBER_CHECK` | 선택. `off`면 정산 직전에 멤버가 그룹에 있는지 텔레그램에 묻지 않는다. 샘플 멤버가 실제 그룹에 없는 dev에서만 쓴다 |
| `DASHBOARD_URL` | 미니 앱 주소 (`https://t.me/...`) |

## 주소

- `POST /jobs/weekly-settlement`: 지난주를 정산하고 그룹에 올린다. `?week=2027-01-11`로 놓친 주차를 지정할 수 있다. 여러 번 실행해도 벌금과 메시지는 한 번만 생긴다.
- `POST /telegram/webhook`: 인증 사진을 저장하고 며칠 인증인지 답장한다. 글을 쓰거나 들어온 사람을 멤버로 등록하고, 나가거나 추방된 사람을 뺀다. 텔레그램 웹훅의 `allowed_updates`에 `message`와 `chat_member`가 있어야 하고, 봇이 그룹 관리자여야 한다. 운영 봇은 아직 기존 Firebase 함수가 처리한다.
- `POST /auth/telegram`: 텔레그램이 서명한 사용자 정보를 확인하고 로그인시킨다.
- `/`, `/members`, `/paid`, `/rest/{id}`: 대시보드 화면. 그룹의 활성 멤버만 볼 수 있고 요청마다 확인한다.
- `/ops`, `/ops/members`, `/ops/member/{id}`, `/ops/rest`, `/ops/bank`(거래내역 올리기와 입금 분류): 운영자 화면. 운영자인지 요청마다 확인한다.
- `GET /health`

## 테스트

```bash
./test.sh       # 전체. Firestore 에뮬레이터를 켜고 끝나면 끈다 (gcloud, Java 필요)
dotnet test     # 에뮬레이터가 필요한 테스트는 건너뛴다
```

## 배포

`.github/workflows/server.yml`이 테스트를 통과한 코드를 배포한다. `dev` 브랜치는 `extensive-reading-dev`로, `main` 브랜치는 `extensive-reading-prod`로 간다. 직접 배포할 때는 이렇게 한다.

```bash
./deploy.sh extensive-reading-dev
```

매주 정산은 `.github/workflows/settlement.yml`이 앱을 호출해서 실행한다. GitHub는 `main` 브랜치에서만 예약 실행을 하므로 자동 정산은 `main`에 합친 뒤부터 돈다.

GitHub는 저장된 키 없이 Workload Identity로 GCP에 로그인한다. 각 프로젝트의 `github-deploy` 서비스 계정을 쓰며, 이 저장소의 정해진 브랜치(`dev`는 dev 프로젝트, `main`은 prod 프로젝트)에서만 쓸 수 있다. prod에는 아직 만들지 않았다.

Docker는 필요 없다. .NET SDK가 이미지를 만들어 Artifact Registry에 올린다. Cloud Run의 환경 변수와 비밀값(Secret Manager)은 배포할 때 바뀌지 않는다.

## 화면 스타일

`src/ExtensiveReading.Web/wwwroot/seed/`는 [SEED Design](https://seed-design.io)의 `@seed-design/css` 3.7.1에서 그대로 가져온 파일이다(Apache 2.0). 직접 고치지 않고, 새 버전으로 바꿀 때는 `npm pack @seed-design/css`로 받아 `base.min.css`(이름은 `base.css`), `recipes/action-button.css`, `recipes/callout.css`, `LICENSE`, `NOTICE`를 덮어쓴다. 우리 스타일은 `wwwroot/app.css`, 버튼 종류는 `Seed.cs`에 있다.
