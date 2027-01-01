{
  const app = window.Telegram?.WebApp;
  app?.ready();
  app?.expand();

  if (app?.initData) {
    // Telegram has its own light or dark setting, which can differ from the phone's.
    const applyTheme = () => {
      sessionStorage.setItem("scheme", app.colorScheme);
      applyScheme(); // In App.razor.
      const color = app.colorScheme === "dark" ? "#16171b" : "#ffffff"; // SEED's bg-layer-default
      if (app.isVersionAtLeast("6.9")) { app.setHeaderColor(color); app.setBackgroundColor(color); }
      if (app.isVersionAtLeast("7.10")) app.setBottomBarColor(color);
    };
    applyTheme();
    app.onEvent("themeChanged", applyTheme);

    if (app.isVersionAtLeast("6.1")) {
      const path = location.pathname;
      const parent = path.startsWith("/ops/member/") ? "/ops/members"
        : new URLSearchParams(location.search).has("who") ? "/members"
        : path === "/members" || path === "/paid" || path.startsWith("/rest/") ? "/" : null;
      if (parent) { app.BackButton.onClick(() => location.assign(parent)); app.BackButton.show(); } else app.BackButton.hide();

      if (document.querySelector(".notice-box")) app.HapticFeedback.notificationOccurred(document.querySelector(".notice-box[role=alert]") ? "error" : "success");
      document.addEventListener("submit", () => app.HapticFeedback.impactOccurred("light"));
    }
  }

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
