# 새 독서 인증 앱 (.NET 10)

기능과 개발 순서는 [docs/features.md](../docs/features.md)에 있다. 아직 배포하지 않았고 화면도 없다.

- `src/ExtensiveReading.Core`: 날짜와 주차, 집계, 휴독권, 정산, 벌금 장부. 외부 의존이 없다.
- `src/ExtensiveReading.Data`: Firestore 저장. 기존 `users`, `cert_events`는 읽기만 한다.
- `tests/ExtensiveReading.Tests`: `Fixtures/typescript-parity.json`은 기존 TypeScript 코드를 실행해 만든 비교용 데이터다.

## 테스트

```bash
./test.sh       # 전체. Firestore 에뮬레이터를 켜고 끝나면 끈다 (gcloud, Java 필요)
dotnet test     # 에뮬레이터가 필요한 테스트는 건너뛴다
```
