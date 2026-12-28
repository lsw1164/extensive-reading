{
  const app = window.Telegram?.WebApp;
  app?.ready();
  app?.expand();

  const open = document.getElementById("open");
  const fail = text => {
    open.querySelector("h1").textContent = "열지 못했어요";
    document.getElementById("open-text").textContent = text;
  };

  if (open && !app?.initData) {
    fail("텔레그램 그룹의 ‘내 내역 보기’ 버튼으로 열어 주세요.");
  } else if (open) {
    fetch("/auth/telegram", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ initData: app.initData }) })
      .then(r => r.ok ? location.replace(open.dataset.return) : fail("창을 닫고 텔레그램에서 다시 열어 주세요."))
      .catch(() => fail("인터넷 연결을 확인하고 다시 열어 주세요."));
  } else {
    // Someone may switch Telegram accounts on the same phone while the old sign-in is still remembered.
    const user = app?.initDataUnsafe?.user?.id;
    const signedIn = document.body.dataset.user;
    if (user && signedIn && String(user) !== signedIn) location.replace("/open");
  }
}
