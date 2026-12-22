(() => {
  const overlay = document.createElement("dialog");
  const dark = matchMedia("(prefers-color-scheme: dark)").matches;
  Object.assign(overlay.style, {
    position: "fixed", inset: "0", margin: "0", padding: "0", border: "0",
    width: "100vw", height: "100vh", maxWidth: "none", maxHeight: "none",
    display: "grid", placeContent: "center", justifyItems: "center", gap: "18px",
    color: dark ? "#eef1f7" : "#293143", background: dark ? "#191d26" : "#f6f8fc",
    font: "15px system-ui, sans-serif"
  });
  overlay.setAttribute("aria-label", "正在关闭工作台");
  overlay.append(document.createElement("progress"), "正在关闭工作台与后台任务，请稍候…");
  overlay.addEventListener("cancel", event => event.preventDefault());
  document.body.appendChild(overlay);
  overlay.showModal();
})();
