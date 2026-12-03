const byId = id => document.getElementById(id);
function node(tag, className, text) {
  const element = document.createElement(tag);
  if (className) element.className = className;
  if (text != null) element.textContent = text;
  return element;
}

function feedback(id, message) {
  const target = typeof id === "string" ? byId(id) : id;
  target.textContent = message || "";
  target.hidden = !message;
}

function folderName(path) {
  return path.replace(/[\\/]+$/, "").split(/[\\/]/).at(-1) || path;
}

function setBusy(dialog, busy) {
  dialog.dataset.busy = String(busy);
  dialog.querySelectorAll("[data-close]").forEach(button => { button.disabled = busy; });
}

function beginDialogSave(dialog, button, label) {
  const previousLabel = button.textContent, closedBy = dialog.getAttribute("closedby");
  const controls = [...dialog.querySelectorAll("button")].map(control => [control, control.disabled]);
  const fields = [...dialog.querySelectorAll(".dialog-body")].map(body => [body, body.inert]);
  setBusy(dialog, true);
  dialog.setAttribute("closedby", "none");
  controls.forEach(([control]) => { control.disabled = true; });
  fields.forEach(([body]) => { body.inert = true; });
  button.setAttribute("aria-busy", "true");
  button.textContent = label;
  return () => {
    setBusy(dialog, false);
    controls.forEach(([control, disabled]) => { control.disabled = disabled; });
    fields.forEach(([body, inert]) => { body.inert = inert; });
    if (closedBy == null) dialog.removeAttribute("closedby");
    else dialog.setAttribute("closedby", closedBy);
    button.removeAttribute("aria-busy");
    button.textContent = previousLabel;
    if (dialog.open) button.focus();
  };
}

export { beginDialogSave, byId, feedback, folderName, node, setBusy };
