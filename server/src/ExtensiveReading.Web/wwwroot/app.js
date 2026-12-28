{
  const app = window.Telegram?.WebApp;
  app?.ready();
  app?.expand();

  const open = document.getElementById("open");
  const fail = text => {
    open.querySelector("h1").textContent = "열지 못했어요";
    document.getElementById("open-text").textContent = text;
  };

  const login = document.getElementById("login");
  const signOut = document.getElementById("sign-out");
  if (signOut && !app?.initData) signOut.hidden = false;

  if (open && !app?.initData && login) {
    open.querySelector("h1").textContent = "독서 인증";
    document.getElementById("open-text").textContent = "모임 그룹에 있는 텔레그램 계정으로 로그인하세요.";
    login.hidden = false;
  } else if (open && !app?.initData) {
    fail("텔레그램 그룹의 ‘내 벌금 확인 및 납부 알리기’ 버튼으로 열어 주세요.");
  } else if (open) {
    fetch("/auth/telegram", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ initData: app.initData }) })
      .then(r => r.ok ? location.replace(open.dataset.return) : fail("창을 닫고 텔레그램에서 다시 열어 주세요."))
      .catch(() => fail("인터넷 연결을 확인하고 다시 열어 주세요."));
  } else {
    // Someone may switch Telegram accounts on the same phone while the old sign-in is still remembered.
    const user = app?.initDataUnsafe?.user?.id;
    const signedIn = document.body.dataset.user;
    if (user && signedIn && String(user) !== signedIn) location.replace("/open?ReturnUrl=" + encodeURIComponent(location.pathname + location.search));
  }
}
