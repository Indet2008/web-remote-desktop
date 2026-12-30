# Remote

**English:** Control your Windows PC from a web browser. See the [English user guide](USAGE_EN.md). The interface is available in English and Korean. By default only Korean IPs can connect (set `"AllowedCountry": ""` to change this).

집 PC(Windows) 화면을 브라우저로 보고 마우스·키보드로 조작하는 원격 데스크톱 프로그램입니다.
설치할 것 없이 `Remote.exe` 하나로 동작하고, 접속하는 쪽은 브라우저만 있으면 됩니다.

## 주요 기능

- **원격 화면**: H.264·HEVC 영상 압축(Media Foundation + WebCodecs)과 JPEG 타일을 섞어 보내고, 멈추면 고화질/무손실로 덮어쓰기, 화질·해상도 선택, 여러 모니터, 화면이 멈추면 자동 선명화
- **게임 모드**: 캡처·변환·인코딩을 GPU 안에서 처리, 회선에 맞춘 화질 자동 조절, 접속한 쪽에서 그리는 커서, 마우스 고정(상대 이동), 48kHz 스테레오 소리
- **가상 모니터**: 모니터가 없는 PC에 접속할 때 60Hz 가상 모니터를 자동으로 켜고 끔 (Parsec Virtual Display Driver 사용)
- **조작**: 마우스(클릭·드래그·휠), 키보드(단축키·한글), 클립보드 공유, 파일 주고받기, PC 소리 듣기
- **휴대폰**: 확대·이동, 특수키 바(Ctrl/Alt/Win/화살표/F키), 터치패드 모드, 홈 화면 앱(PWA)
- **보안**: 한국 IP만 접속 허용, VPN·프록시 차단(proxycheck.io 키 필요), 이메일 인증 계정, 2단계 인증(OTP), IP·계정 잠금, 새 위치 로그인 알림 메일, 중요 작업 본인 확인, 서명된 업데이트만 설치, CSP 등 보안 헤더
- **관리**: 원격 터미널(cmd/PowerShell), 프로그램 목록·강제 종료, 서비스 관리, 전원 제어·예약, 접속 기록 화면, 스크린샷, 자동 실행, GitHub 릴리스 자동 업데이트, 접속·로그인 기록(SQLite), PC 상태(CPU·온도·메모리·네트워크)
- **여러 PC**: 메인 PC 하나로 다른 PC 원격, 꺼진 PC 켜기(Wake-on-LAN), 모든 PC 한 번에 업데이트
- **호스트 보호**: 트레이 메뉴의 보기만 허용·원격 끊기, 원격으로 종료 막기
- **잠금 화면·UAC 조작**: 선택해서 켜는 Windows 서비스(`RemoteSecure`)로 보안 화면을 보고 조작
- **안정성**: 멈춤 감시 후 자동 재시작, 절전 방지, 공인 IP 변경 알림, 로그인 없이 쓰는 비상 제어(`/emergency`)

## 요구 사항

- Windows 10 1703 이상 / Windows 11 (64비트)
- 외부 접속: 공유기 포트포워딩(외부 443 → PC 8443), HTTPS 인증서(PFX)

## 시작하기

1. [릴리스](../../releases/latest)에서 `Remote.exe`, `autostart.bat` 를 받아 같은 폴더에 둡니다.
2. `Remote.exe` 를 관리자 권한으로 실행하고 첫 계정(이메일·비밀번호·인증번호)을 만듭니다.
3. 브라우저에서 `http://localhost:8443` 으로 접속해 확인합니다.
4. `autostart.bat` 를 실행해 로그인 시 자동 실행되게 등록합니다.
5. 인증서를 발급해 `config.json` 의 `CertificatePath`, `CertificatePassword` 를 채웁니다.

자세한 설정은 [사용방법.txt](사용방법.txt) 를 참고하세요.

### config.json 에 직접 넣어야 하는 값

`config.json` 은 처음 실행할 때 `Remote.exe` 옆에 만들어집니다.

| 항목 | 용도 | 비우면 |
|---|---|---|
| `PublicDomain` | 접속할 내 도메인 | `localhost`·집 안 IP 로만 안내 |
| `CertificatePath`, `CertificatePassword` | HTTPS 인증서(PFX) | 암호화되지 않은 HTTP (인터넷에 열지 마세요) |
| `Smtp` | 알림·인증번호 메일 | 메일을 보내지 않음 |
| `ProxyCheckKey` | VPN·프록시 차단 | VPN 차단 꺼짐 |
| `GitHubRepo`, `AutoUpdate` | 자동 업데이트 | 업데이트 확인 안 함 |

`AllowedCountry` 기본값은 `"KR"` 이라 한국 IP 와 집 안 네트워크에서만 접속됩니다. 다른 나라에서 쓰려면 `""` 로 바꾸세요.

> `config.json`, `remote.db`, `*.pfx`, `logs/` 에는 비밀번호와 접속 기록이 들어 있습니다. 공개하거나 커밋하지 마세요.

## 콘솔 명령어

Remote 창에 입력합니다. `help` 로 전체 목록을 볼 수 있습니다.

| 명령어 | 기능 |
|---|---|
| `status` | 버전, 접속 중인 사람, 공인 IP, 인증서 만료일 |
| `users` / `adduser` / `deluser 이메일` | 계정 관리 |
| `sessions` / `kick 이메일` | 로그인된 기기, 강제 로그아웃 |
| `logins` / `conns` | 로그인·원격 접속 기록 |
| `update` | 업데이트 확인·설치 |
| `emergency` | 비상 제어 키 보기 |
| `stop` | 종료 |

## 빌드

```bash
dotnet publish -c Release -o publish
```

.NET 10 SDK가 필요합니다. 결과물은 단일 실행 파일 `publish/Remote.exe` 입니다.

### 업데이트 서명

자동 업데이트는 `Security/UpdateSignature.cs` 의 공개 키로 서명을 확인합니다. 직접 고쳐서 배포하려면 키를 새로 만들고 공개 키를 바꾸세요.

```bash
openssl ecparam -name prime256v1 -genkey -noout -out update_sign.pem
openssl ec -in update_sign.pem -pubout -outform DER | base64 -w0
REMOTE_SIGN_KEY=/안전한/곳/update_sign.pem python3 scripts/sign_release.py notes.md
```

서명 키(`update_sign.pem`)는 절대 저장소에 올리지 마세요.

## 라이선스

[MIT](LICENSE) 라이선스입니다. 누구나 쓰고, 고치고, 배포할 수 있습니다.

## 사용한 오픈소스

[THIRD-PARTY.md](THIRD-PARTY.md) 를 참고하세요.

## 구조

```
Remote/
├─ Program.cs          시작 순서 (설정 읽기, 웹 서버 준비, API 등록, 감시·업데이트 시작)
├─ Remote.csproj       프로젝트 설정 (버전, 패키지)
├─ app.manifest        관리자 권한·DPI 설정
├─ App/                프로그램 공통
│  ├─ State.cs           공유 상태 (설정, DB, 로그인 잠금, 접속 목록 등)
│  ├─ Helpers.cs         로그인 확인, 본인 재확인, 로그, 계정 만들기
│  ├─ ConsoleCommands.cs Remote 창 명령어 (status, users, kick, update …)
│  ├─ Updates.cs         GitHub 릴리스 자동 업데이트
│  ├─ Requests.cs        API 요청 형식
│  └─ LogQueue.cs        멈추지 않는 로그 출력
├─ Web/                웹 API
│  ├─ Pages.cs           화면 파일, 비상 제어(/emergency)
│  ├─ AuthApi.cs         로그인, 본인 확인, 로그아웃
│  ├─ AccountApi.cs      계정, 2단계 인증, 비밀번호, 사용자, 기기 로그아웃
│  ├─ FilesApi.cs        파일 주고받기
│  ├─ ToolsApi.cs        터미널, 프로그램, 서비스, 기록, 전원 예약
│  ├─ SystemApi.cs       상태 확인, 전원, 자동 실행, 업데이트
│  └─ StreamApi.cs       원격 화면 웹소켓(/ws)
├─ Stream/             화면·소리·입력 전송
│  ├─ StreamSession.cs   웹소켓 세션 (화면 보내기, 입력 받기, 코덱 선택)
│  ├─ ScreenCapture.cs   화면 캡처(GDI), JPEG 타일, NV12 변환
│  ├─ FrameDiff.cs       바뀐 영역 계산
│  ├─ VideoEncoder.cs    H.264/HEVC 인코더 (Media Foundation, 하드웨어·소프트웨어)
│  ├─ AudioCapture.cs    PC 소리 캡처 (WASAPI)
│  ├─ InputInjector.cs   마우스·키보드 입력
│  └─ ClipboardSync.cs   클립보드
├─ Security/           보안·알림
│  ├─ Totp.cs            2단계 인증
│  ├─ GeoFilter.cs       국가 IP 제한
│  ├─ CertificateStore.cs  HTTPS 인증서 자동 다시 읽기
│  ├─ Mailer.cs          알림 메일
│  └─ PublicIpWatcher.cs 공인 IP 변경 감시
├─ Tools/              원격 관리 기능
│  ├─ TerminalSession.cs 원격 터미널 (cmd/PowerShell)
│  ├─ ProcessList.cs     프로그램 목록·강제 종료
│  ├─ ServiceList.cs     Windows 서비스 관리
│  ├─ FileTransfer.cs    파일 주고받기
│  └─ PowerSchedule.cs   전원 예약
├─ Platform/           Windows·설정·저장소
│  ├─ SystemControl.cs   전원, 자동 실행, 업데이트
│  ├─ SystemStats.cs     CPU·메모리·온도·네트워크
│  ├─ Native.cs          Windows API 선언
│  ├─ Database.cs        SQLite (계정, 세션, 기록, 설정)
│  └─ AppConfig.cs       config.json 설정
├─ wwwroot/            웹 화면 (index.html, emergency.html, admin.css, 아이콘, manifest)
├─ geo/                한국 IP 대역 목록 (exe 에 포함)
└─ scripts/            autostart.bat (자동 실행 등록)
```
