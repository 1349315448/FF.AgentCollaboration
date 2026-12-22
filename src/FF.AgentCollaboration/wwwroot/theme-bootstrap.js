(function () {
  let preference;
  try { preference = localStorage.getItem("ff.workbench.theme"); } catch {}
  const theme = preference === "dark" || preference === "light" ? preference
    : matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
  document.documentElement.dataset.theme = theme;
  document.documentElement.style.colorScheme = theme;
})();
