"use strict";

const $ = id => document.getElementById(id);
const labels = { bags: "Bags", bank: "Bank", mail: "Mail", auctions: "Auctions" };
const vaults = { bags: "Bags", bank: "Bank", mail: "Mail" };
const symbols = { bags: "\u25a7", bank: "\u25c8", mail: "\u2709", auctions: "\u2696" };
const kinds = { buy: "Purchase", sale: "Sale", expired: "Expired", cancelled: "Cancelled", income: "Income", expense: "Expense" };
const state = { data: null, prices: new Map(), character: "", location: "", mode: "items", page: 1, tab: "overview", pulseVersion: 0, tradeVersion: 0 };
const number = value => new Intl.NumberFormat().format(value);
const dateTime = value => new Date(value).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
const node = (tag, className, text) => {
  const element = document.createElement(tag);
  if (className) element.className = className;
  if (text !== undefined) element.textContent = text;
  return element;
};
const empty = (title, description) => {
  const element = node("div", "empty");
  element.append(node("strong", "", title), document.createTextNode(description));
  return element;
};

function money(copper, signed = false) {
  if (copper === null || copper === undefined) {
    const unknown = node("span", "dim", "\u2014");
    unknown.title = "No positive market price available";
    return unknown;
  }
  const amount = Math.round(Math.abs(copper));
  const element = node("span", `money${signed && copper !== 0 ? (copper < 0 ? " negative" : " positive") : ""}`);
  if (copper < 0) element.append(document.createTextNode("\u2212"));
  const values = [Math.floor(amount / 10000), Math.floor(amount % 10000 / 100), amount % 100];
  for (let index = 0; index < values.length; index++) {
    if (index === 0 || values[index] !== 0) {
      const part = node("span", index ? "coin-part" : "");
      part.append(document.createTextNode(number(values[index])), node("small", ["gold", "silver", "copper"][index], ["g", "s", "c"][index]));
      element.append(part);
    }
  }
  return element;
}

function freshness(value) {
  const elapsed = Math.max(0, Date.now() - new Date(value).getTime());
  if (elapsed < 60000) return "Saved just now";
  if (elapsed < 3600000) return `Saved ${Math.floor(elapsed / 60000)}m ago`;
  if (elapsed < 86400000) return `Saved ${Math.floor(elapsed / 3600000)}h ago`;
  return `Saved ${Math.floor(elapsed / 86400000)}d ago`;
}

function priceFor(item) {
  return state.prices.get(`${item.entityType}:${item.entityId}`);
}

function itemName(item) {
  return priceFor(item)?.name || item.name || (item.entityId ? `${item.entityType === "pet" ? "Pet species" : "Item"} #${item.entityId}` : item.itemString);
}

function unitValue(item) {
  const price = priceFor(item)?.marketValue;
  return price > 0 ? price : null;
}

// Average cost per held unit, account-wide. Units without a TSM buy or manual lot are valued at market (estimated).
function unitCost(item) {
  const cost = state.costs?.get(item.itemString);
  if (!cost || !cost.held) return null;
  const known = cost.trackedUnits + cost.manualUnits;
  const market = unitValue(item);
  if (cost.estimatedUnits && market === null) return known ? { value: (cost.trackedCost + cost.manualCost) / known, cost, partial: true } : null;
  return { value: (cost.trackedCost + cost.manualCost + cost.estimatedUnits * (market ?? 0)) / cost.held, cost, partial: false };
}

function parseMoney(text) {
  const value = text.trim().toLowerCase().replaceAll(",", "");
  if (/^\d+(\.\d{1,4})?$/.test(value)) return Math.round(Number(value) * 10000);
  const match = value.match(/^(?:(\d+)\s*g)?\s*(?:(\d+)\s*s)?\s*(?:(\d+)\s*c)?$/);
  if (!match || !value || Number(match[2] || 0) > 99 || Number(match[3] || 0) > 99) return null;
  return Number(match[1] || 0) * 10000 + Number(match[2] || 0) * 100 + Number(match[3] || 0);
}

function locations() {
  return state.data.locations.filter(location => !state.character || location.character === state.character);
}

function stockRows(selectedLocation = "") {
  return locations().filter(location => !selectedLocation || location.location === selectedLocation)
    .flatMap(location => location.items.map(item => ({ ...item, character: location.character, location: location.location, savedAt: location.savedAt })));
}

// Soulbound units can't be sold. They are never auction listings, so only bags/bank/mail units lose value,
// spread evenly across those locations because TSM doesn't say which copy is bound.
function sellableShare(item, location) {
  const bound = state.bound?.get(item.itemString);
  if (!bound || location === "auctions") return 1;
  const held = state.vaultHeld.get(item.itemString) || 0;
  return held ? Math.max(0, held - bound) / held : 1;
}

function totals(rows) {
  let units = 0, value = 0, unpriced = 0, bound = 0;
  const unique = new Set();
  for (const item of rows) {
    units += item.quantity;
    unique.add(item.itemString);
    const sellable = item.quantity * sellableShare(item, item.location);
    bound += item.quantity - sellable;
    const price = unitValue(item);
    if (price === null) unpriced += sellable;
    else value += price * sellable;
  }
  return { units, value, unpriced: Math.round(unpriced), bound: Math.round(bound), unique: unique.size };
}

function metric(label, value, description, icon) {
  const element = node("article", "metric");
  const heading = node("div", "metric-label", label);
  heading.append(node("span", "metric-icon", icon));
  const main = node("div", "metric-value");
  main.append(value instanceof Node ? value : document.createTextNode(value));
  element.append(heading, main, node("div", "metric-description", description));
  return element;
}

async function request(path) {
  const response = await fetch(path, { cache: "no-store" });
  if (!response.ok) throw new Error("Unable to load data. Check database connectivity and retry.");
  return response.json();
}

function route() {
  const tab = location.hash.slice(1);
  state.tab = ["overview", "inventory", "auctions", "trading"].includes(tab) ? tab : "overview";
  for (const name of ["overview", "inventory", "auctions", "trading"]) $(`${name}-page`).hidden = name !== state.tab;
  for (const link of document.querySelectorAll("[data-nav]")) {
    const active = link.dataset.nav === state.tab;
    link.classList.toggle("active", active);
    if (active) link.setAttribute("aria-current", "page");
    else link.removeAttribute("aria-current");
  }
  const text = {
    overview: ["Overview", "KNOW WHAT YOU OWN", "Your empire, at a glance.", "Every character. Every vault. One clear picture."],
    inventory: ["Inventory", "OPEN YOUR VAULTS", "Every item. Every vault.", "Bags, bank, and mail, exactly where you left them."],
    auctions: ["Active actions", "ON THE AUCTION HOUSE", "What you have listed.", "Your auctions from TSM's last saved Auction House visit."],
    trading: ["Trading ledger", "FOLLOW THE GOLD", "The story behind your gold.", "Purchases, sales, and the details that matter."]
  }[state.tab];
  for (const [id, value] of [["breadcrumb", text[0]], ["eyebrow", text[1]], ["page-title", text[2]], ["page-description", text[3]]]) $(id).textContent = value;
  document.title = `Gilded | ${text[0]}`;
  if (state.data && state.tab === "trading") loadTrades();
}

async function refresh() {
  $("refresh").disabled = true;
  $("error").hidden = true;
  try {
    state.data = await request("/api/dashboard");
    state.prices = new Map(state.data.prices.map(price => [`${price.entityType}:${price.entityId}`, price]));
    state.costs = new Map((state.data.costs || []).map(cost => [cost.itemString, cost]));
    state.bound = new Map((state.data.soulbound || []).map(entry => [entry.itemString, entry.boundUnits]));
    state.vaultHeld = new Map();
    for (const location of state.data.locations) {
      if (location.location === "auctions") continue;
      for (const item of location.items) state.vaultHeld.set(item.itemString, (state.vaultHeld.get(item.itemString) || 0) + item.quantity);
    }
    const characters = state.data.characters;
    $("character").replaceChildren(new Option("All characters", ""));
    for (const character of characters) $("character").add(new Option(character, character));
    if (!characters.includes(state.character)) state.character = "";
    $("character").value = state.character;
    $("app").hidden = false;
    $("price-warning").hidden = state.data.pricesAvailable;
    $("read-at").textContent = `Read from database ${dateTime(state.data.readAt)}`;
    render();
    await loadPulse();
    if (state.tab === "trading") await loadTrades();
  } catch (error) {
    $("error").textContent = `${error.message} Your last displayed data, if any, has not been refreshed.`;
    $("error").hidden = false;
  } finally {
    $("loading").hidden = true;
    $("refresh").disabled = false;
  }
}

function render() {
  renderSummary();
  renderLocations();
  renderCharacters();
  renderInventory();
  renderAuctions();
}

function goldFor(character) {
  return (state.data.gold || []).find(entry => entry.character === character);
}

function liquidGold() {
  const roster = new Set([...locations().map(location => location.character), ...(state.data.gold || []).map(entry => entry.character)]);
  const selected = [...roster].filter(character => !state.character || character === state.character);
  const known = selected.map(goldFor).filter(Boolean);
  return { copper: known.reduce((sum, entry) => sum + entry.copper, 0), known: known.length, total: selected.length };
}

function renderSummary() {
  const rows = stockRows();
  const total = totals(rows);
  const caches = locations();
  const characters = new Set(caches.map(cache => cache.character));
  const pricedRows = rows.filter(row => unitValue(row) !== null);
  const gold = liquidGold();
  const worth = gold.copper + total.value;
  const liquidNote = !gold.known ? "No saved gold yet \u00b7 log in with TSM enabled"
    : `${worth ? Math.round(gold.copper / worth * 100) : 0}% of estimated worth \u00b7 ${gold.known}/${gold.total} characters known`;
  $("inventory-count").textContent = number(new Set(rows.filter(row => row.location in vaults).map(row => row.itemString)).size);
  $("metrics").replaceChildren(
    metric("Liquid gold", gold.known ? money(gold.copper) : "\u2014", liquidNote, "\u25c9"),
    metric("Estimated stock value", pricedRows.length ? money(total.value) : "\u2014", `${number(total.unpriced)} units without a price${total.bound ? ` \u00b7 ${number(total.bound)} soulbound` : ""} \u00b7 before fees`, "\u25c8"),
    metric("Items in stock", number(total.units), `${number(total.unique)} distinct item strings`, "\u25a7"),
    metric("Characters tracked", number(Math.max(characters.size, gold.total)), `${number(caches.length)} cached locations \u00b7 ${number(caches.filter(cache => cache.items.length === 0).length)} saved as empty`, "\u2659")
  );
  const times = caches.map(cache => new Date(cache.savedAt).getTime());
  $("source-status").textContent = times.length
    ? `TSM inventory \u00b7 ${number(caches.length)} caches \u00b7 newest save ${dateTime(Math.max(...times))}`
    : "No inventory caches imported yet. Open your characters and save TSM data.";
}

function renderLocations() {
  const total = totals(stockRows());
  const elements = [];
  for (const [key, label] of Object.entries(labels)) {
    const rows = stockRows(key);
    const values = totals(rows);
    const caches = locations().filter(location => location.location === key);
    const row = node("div", "location-row");
    row.dataset.location = key;
    const description = node("div", "location-description");
    description.append(node("strong", "", label), node("small", "", `${number(values.units)} units \u00b7 ${number(caches.length)} caches`));
    const track = node("div", "bar-track");
    const bar = node("span");
    bar.style.width = `${total.units ? values.units / total.units * 100 : 0}%`;
    track.append(bar);
    description.append(track);
    const value = node("div", "location-value");
    value.append(rows.some(row => unitValue(row) !== null) ? money(values.value) : node("span", "dim", "\u2014"));
    value.append(node("small", "", caches.length ? `${number(values.unique)} item types` : "Not exported"));
    row.append(node("span", "location-icon", symbols[key]), description, value);
    elements.push(row);
  }
  $("location-breakdown").replaceChildren(...elements);
}

function renderCharacters() {
  const roster = [...new Set([...locations().map(location => location.character),
    ...(state.data.gold || []).map(entry => entry.character)])].filter(character => !state.character || character === state.character).sort();
  $("roster-count").textContent = `${roster.length} tracked`;
  $("characters").replaceChildren(...roster.map(character => {
    const caches = locations().filter(location => location.character === character);
    const rows = caches.flatMap(location => location.items.map(item => ({ ...item, location: location.location })));
    const total = totals(rows);
    const button = node("button", "character-card");
    button.type = "button";
    const info = node("span", "character-info");
    const wallet = node("small", "wallet");
    const gold = goldFor(character);
    wallet.append(document.createTextNode("Gold "), gold ? money(gold.copper) : node("span", "dim", "unknown"));
    info.append(node("strong", "", character), wallet, node("small", "", `${number(total.units)} units \u00b7 ${caches.length}/4 locations cached`));
    const worth = node("span", "character-worth");
    worth.append(rows.some(row => unitValue(row) !== null) ? money(total.value) : node("span", "dim", "\u2014"),
      node("small", "", total.unpriced ? `${number(total.unpriced)} unpriced units` : "Estimated market value"));
    button.append(node("span", "avatar", character.slice(0, 1).toUpperCase()), info, worth);
    button.addEventListener("click", () => {
      state.character = character;
      $("character").value = character;
      render();
      loadPulse();
      location.hash = "inventory";
    });
    return button;
  }));
  if (!roster.length) $("characters").append(empty("No characters yet", "Your watcher will populate saved inventories here."));
}

function renderInventory() {
  const rows = stockRows(state.location).filter(row => row.location in vaults);
  const query = $("search").value.trim().toLocaleLowerCase();
  const matching = item => `${itemName(item)} ${item.itemString} ${item.entityId ?? ""}`.toLocaleLowerCase().includes(query);
  const byItem = new Map();
  for (const item of rows.filter(matching)) {
    if (!byItem.has(item.itemString)) byItem.set(item.itemString, { ...item, quantity: 0, locations: {} });
    const group = byItem.get(item.itemString);
    group.quantity += item.quantity;
    group.locations[item.location] = (group.locations[item.location] || 0) + item.quantity;
  }
  const items = [...byItem.values()];
  const sort = $("sort").value;
  items.sort((a, b) => sort === "name" ? itemName(a).localeCompare(itemName(b))
    : sort === "quantity" ? b.quantity - a.quantity || itemName(a).localeCompare(itemName(b))
      : (unitValue(b) ?? -1) * b.quantity - (unitValue(a) ?? -1) * a.quantity || itemName(a).localeCompare(itemName(b)));
  $("inventory-meta").textContent = `${number(items.length)} item strings \u00b7 ${number(items.reduce((sum, item) => sum + item.quantity, 0))} units shown \u00b7 ${state.character || "all characters"}${state.location ? ` \u00b7 ${labels[state.location]}` : ""}`;
  $("inventory-table").hidden = state.mode !== "items";
  $("inventory-locations").hidden = state.mode !== "locations";
  $("items-mode").classList.toggle("active", state.mode === "items");
  $("locations-mode").classList.toggle("active", state.mode === "locations");
  $("items-mode").setAttribute("aria-pressed", String(state.mode === "items"));
  $("locations-mode").setAttribute("aria-pressed", String(state.mode === "locations"));
  $("location-filters").replaceChildren(...Object.entries({ "": "All locations", ...vaults }).map(([key, label]) => {
    const button = node("button", key === state.location ? "active" : "", label);
    button.type = "button";
    button.setAttribute("aria-pressed", String(key === state.location));
    button.addEventListener("click", () => { state.location = key; renderInventory(); });
    return button;
  }));
  if (!items.length) $("inventory-table").replaceChildren(empty("Nothing in this view", "Try another character, location, or search. Empty caches are visible in Verify by location."));
  else {
    const table = createTable(["Item", "Bags", "Bank", "Mail", "Total", "Market / unit", "Stock value", "Cost / unit", "Unrealized"]);
    for (const item of items) {
      const row = node("tr");
      const cell = node("td");
      cell.append(itemCell(item));
      row.append(cell);
      for (const location of Object.keys(vaults)) row.append(node("td", `numeric${item.locations[location] ? "" : " dim"}`, item.locations[location] ? number(item.locations[location]) : "\u2014"));
      row.append(node("td", "numeric quantity", number(item.quantity)));
      const price = unitValue(item);
      const unit = node("td", "numeric");
      const value = node("td", "numeric");
      unit.append(money(price));
      const sellable = Object.entries(item.locations).reduce((sum, [location, quantity]) => sum + quantity * sellableShare(item, location), 0);
      value.append(money(price === null ? null : Math.round(price * sellable)));
      const basis = unitCost(item);
      const costCell = node("td", "numeric cost-cell");
      costCell.append(money(basis ? Math.round(basis.value) : null));
      if (basis?.cost.estimatedUnits) {
        const flag = node("span", "cost-flag", "est.");
        flag.title = `${number(basis.cost.estimatedUnits)} of ${number(basis.cost.held)} units have no recorded buy price${basis.partial ? " or market price" : " and are valued at market"}. Open the item to add one.`;
        costCell.append(flag);
      }
      const gain = node("td", "numeric");
      gain.append(price === null || !basis ? money(null) : money(Math.round((price - basis.value) * sellable), true));
      row.append(unit, value, costCell, gain);
      table.tBodies[0].append(row);
    }
    $("inventory-table").replaceChildren(table);
  }
  if (state.mode === "locations") {
    const cards = [];
    for (const character of [...new Set(locations().map(location => location.character))].sort()) {
      for (const [key, label] of Object.entries(vaults)) {
        if (state.location && key !== state.location) continue;
        const cache = locations().find(location => location.character === character && location.location === key);
        const card = node("article", "location-cache");
        const heading = node("div", "cache-heading");
        const description = node("div");
        description.append(node("h3", "", `${character} \u00b7 ${label}`), node("p", "", cache ? `${freshness(cache.savedAt)} \u00b7 ${dateTime(cache.savedAt)}` : "No saved cache received"));
        if (key === "bags") {
          const gold = goldFor(character);
          const line = node("p", "cache-gold");
          line.append(document.createTextNode("Gold carried: "), gold ? money(gold.copper) : node("span", "dim", "unknown"));
          if (gold) line.append(node("span", "dim", ` \u00b7 saved ${dateTime(gold.savedAt)}`));
          description.append(line);
        }
        heading.append(description, node("span", "pill", cache ? `${number(cache.items.reduce((sum, item) => sum + item.quantity, 0))} units` : "UNKNOWN"));
        card.append(heading);
        if (!cache) card.append(node("div", "cache-unknown", "Not exported. This is unknown, not zero. Visit this location on the character and save TSM data."));
        else {
          const visible = cache.items.filter(matching).sort((a, b) => itemName(a).localeCompare(itemName(b)));
          if (!visible.length) card.append(empty(cache.items.length ? "No search matches" : "Saved as empty", cache.items.length ? "Other items exist in this cache." : "TSM's saved cache contains no items in this location."));
          else {
            const list = node("div", "cache-list");
            const table = createTable(["Item / exact TSM string", "Count"]);
            for (const item of visible) {
              const row = node("tr");
              const cell = node("td");
              cell.append(itemCell(item));
              row.append(cell, node("td", "numeric quantity", number(item.quantity)));
              table.tBodies[0].append(row);
            }
            list.append(table);
            card.append(list);
          }
        }
        cards.push(card);
      }
    }
    $("inventory-locations").replaceChildren(...cards);
    if (!cards.length) $("inventory-locations").append(empty("No inventory imported", "The watcher needs a saved TradeSkillMaster.lua file."));
  }
}

function renderAuctions() {
  const rows = stockRows("auctions");
  const total = totals(rows);
  const priced = rows.filter(row => unitValue(row) !== null);
  const roster = [...new Set(locations().map(location => location.character))].sort();
  const caches = roster.map(character => [character, locations().find(location => location.character === character && location.location === "auctions")]);
  const sellers = new Set(rows.map(row => row.character));
  $("auction-count").textContent = number(total.units);
  $("auction-metrics").replaceChildren(
    metric("Listed value", priced.length ? money(total.value) : "\u2014", `At market value, not your buyout \u00b7 ${number(total.unpriced)} unpriced units`, "\u25c8"),
    metric("Units listed", number(total.units), `${number(total.unique)} distinct item strings`, "\u2696"),
    metric("Characters selling", number(sellers.size), `${number(caches.filter(([, cache]) => cache).length)}/${number(roster.length)} auction caches saved`, "\u2659"),
    metric("Newest auction cache", caches.some(([, cache]) => cache) ? freshness(caches.reduce((newest, [, cache]) => cache && cache.savedAt > newest ? cache.savedAt : newest, "")).replace("Saved ", "") : "\u2014", "Updated when TSM saves after an AH visit", "\u25f7")
  );
  rows.sort((a, b) => (unitValue(b) ?? -1) * b.quantity - (unitValue(a) ?? -1) * a.quantity || itemName(a).localeCompare(itemName(b)) || a.character.localeCompare(b.character));
  $("auction-meta").textContent = `${number(rows.length)} listings grouped by item and character \u00b7 ${state.character || "all characters"}`;
  if (!rows.length) $("auction-table").replaceChildren(empty("No active auctions", "Nothing listed in the saved caches. Post on the Auction House, then /reload or log out so TSM saves."));
  else {
    const table = createTable(["Item", "Character", "Quantity", "Market / unit", "Market value", "Cache saved"]);
    for (const item of rows) {
      const row = node("tr");
      const cell = node("td");
      cell.append(itemCell(item));
      const price = unitValue(item);
      const unit = node("td", "numeric");
      const value = node("td", "numeric");
      unit.append(money(price));
      value.append(money(price === null ? null : price * item.quantity));
      row.append(cell, node("td", "", item.character), node("td", "numeric quantity", number(item.quantity)), unit, value, node("td", "freshness", dateTime(item.savedAt)));
      table.tBodies[0].append(row);
    }
    $("auction-table").replaceChildren(table);
  }
  $("auction-caches").replaceChildren(...caches.map(([character, cache]) => {
    const chip = node("span", `cache-chip${cache ? "" : " unknown"}`);
    chip.append(node("strong", "", character), document.createTextNode(cache
      ? ` \u00b7 ${cache.items.length ? `${number(cache.items.reduce((sum, item) => sum + item.quantity, 0))} units` : "none listed"} \u00b7 ${freshness(cache.savedAt)}`
      : " \u00b7 not exported (unknown)"));
    return chip;
  }));
}

function createTable(headers) {
  const table = node("table");
  const head = node("thead");
  const row = node("tr");
  for (let index = 0; index < headers.length; index++) {
    row.append(node("th", /Count|Bags|Bank|Mail|Auctions|Total|Market|Stock value|Amount|Quantity|Unit price|Cost|Unrealized|Qty/.test(headers[index]) ? "numeric" : "", headers[index]));
  }
  head.append(row);
  table.append(head, node("tbody"));
  return table;
}

function itemIcon(item) {
  const emblem = node("span", "item-emblem");
  emblem.setAttribute("aria-hidden", "true");
  const initial = node("span", "", itemName(item).slice(0, 1).toUpperCase());
  emblem.append(initial);
  if (item.entityType === "item" && Number.isSafeInteger(item.entityId) && item.entityId > 0 && item.entityId <= 2147483647) {
    const image = node("img");
    image.alt = "";
    image.loading = "lazy";
    image.decoding = "async";
    image.addEventListener("load", () => { initial.hidden = true; image.classList.add("loaded"); }, { once: true });
    image.addEventListener("error", () => image.remove(), { once: true });
    image.src = `/api/icons/item/${item.entityId}`;
    emblem.append(image);
  }
  return emblem;
}

function itemCell(item) {
  const cell = node("div", "item-cell");
  const name = itemName(item);
  const text = node("div");
  const button = node("button", "item-name", name);
  button.type = "button";
  button.addEventListener("click", () => showItem(item));
  text.append(button, node("div", "item-identity", item.itemString));
  if (state.bound?.get(item.itemString)) {
    const badge = node("span", "soulbound-badge", "Soulbound");
    badge.title = `${number(state.bound.get(item.itemString))} unit(s) soulbound \u00b7 excluded from market value`;
    button.after(badge);
  }
  cell.append(itemIcon(item), text);
  return cell;
}

function showItem(item) {
  $("detail-icon").replaceChildren(itemIcon(item));
  $("detail-title").textContent = itemName(item);
  $("detail-string").textContent = item.itemString;
  const rows = stockRows().filter(row => row.itemString === item.itemString);
  const total = totals(rows);
  const unit = node("span", "", "Market / unit: ");
  unit.append(money(unitValue(item)));
  const price = priceFor(item);
  const vendor = node("span", "", "Vendor: \u2026");
  $("detail-summary").replaceChildren(node("span", "", `${number(total.units)} units on selected characters`), unit, vendor);
  loadVendor(item, vendor);
  const table = createTable(["Character", "Location", "Count", "Saved file", "Market scan"]);
  for (const entry of rows) {
    const row = node("tr");
    row.append(node("td", "", entry.character), node("td", "", labels[entry.location]),
      node("td", "numeric quantity", number(entry.quantity)), node("td", "freshness", dateTime(entry.savedAt)),
      node("td", "freshness", price?.updatedAt ? dateTime(price.updatedAt) : "Unavailable"));
    table.tBodies[0].append(row);
  }
  $("detail-table").replaceChildren(rows.length ? table : empty("Not in current stock", "This transaction's item does not appear in the selected characters' saved inventory."));
  renderSoulbound(item);
  renderCost(item);
  if (!$("item-dialog").open) $("item-dialog").showModal();
}

// Alliance/Horde AH deposit: share of vendor sell value per auction length (measured on WoW Forever, min 1c).
const depositRates = [["2h", 0.05], ["8h", 0.2], ["24h", 0.6]];
const deposit = (vendorSell, rate) => Math.max(1, Math.floor(vendorSell * rate));

async function loadVendor(item, target) {
  if (item.entityType !== "item" || !Number.isSafeInteger(item.entityId) || item.entityId <= 0) { target.remove(); return; }
  try {
    const response = await fetch(`/api/items/${item.entityId}/vendor`);
    if (!response.ok) throw new Error(String(response.status));
    const { vendorSell } = await response.json();
    if (!target.isConnected) return;
    if (!Number.isSafeInteger(vendorSell)) { target.textContent = "Vendor: unknown (not on Wowhead)"; return; }
    target.replaceChildren("Vendor: ", money(vendorSell), " \u00b7 8h deposit: ", money(deposit(vendorSell, 0.2)));
    target.title = `Deposit per unit if unsold: ${depositRates.map(([length, rate]) => `${length} ${deposit(vendorSell, rate)}c`).join(" \u00b7 ")}`;
  } catch {
    if (target.isConnected) target.textContent = "Vendor: unavailable";
  }
}

function renderSoulbound(item) {
  const section = $("detail-bound");
  const held = state.vaultHeld.get(item.itemString) || 0;
  const current = state.bound.get(item.itemString) || 0;
  if (!held && !current) { section.replaceChildren(); section.hidden = true; return; }
  section.hidden = false;
  const label = node("label", "bound-toggle");
  const toggle = node("input");
  toggle.type = "checkbox";
  toggle.checked = current > 0;
  const text = node("span");
  text.append(node("strong", "", "Soulbound"), node("small", "", "Equipped or bound copies can't be sold, so they get no market value."));
  label.append(toggle, text);
  const count = node("input", "bound-count");
  Object.assign(count, { type: "number", min: 1, max: Math.max(held, current), value: current || held || 1 });
  count.setAttribute("aria-label", "Soulbound units");
  const countLabel = node("label", "bound-units", "Units");
  countLabel.append(count, node("span", "dim", ` of ${number(held)} in bags, bank and mail`));
  countLabel.hidden = held <= 1 && current <= 1;
  const error = node("p", "lot-error");
  error.setAttribute("role", "alert");
  const save = units => changeItem(item, fetch("/api/soulbound", { method: "PUT", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ itemString: item.itemString, boundUnits: units }) }), error, section);
  toggle.addEventListener("change", () => save(toggle.checked ? Math.max(1, Math.min(Number(count.value) || held, Math.max(held, 1))) : 0));
  count.addEventListener("change", () => {
    const units = Number(count.value);
    if (!Number.isInteger(units) || units < 1 || units > Math.max(held, current)) { error.textContent = `Enter 1 to ${number(Math.max(held, current))}.`; return; }
    if (toggle.checked) save(units);
  });
  section.replaceChildren(label, countLabel, error);
}

function renderCost(item) {
  const cost = state.costs.get(item.itemString) || { held: 0, trackedUnits: 0, trackedCost: 0, manualUnits: 0, manualCost: 0, estimatedUnits: 0 };
  const lots = (state.data.lots || []).filter(lot => lot.itemString === item.itemString);
  const basis = unitCost(item);
  const section = $("detail-cost");
  const heading = node("div", "cost-heading");
  const average = node("span", "", "Average cost / unit: ");
  average.append(money(basis ? Math.round(basis.value) : null));
  heading.append(node("h3", "", "Cost basis \u00b7 all characters"), average);
  const layers = node("div", "cost-layers");
  const layer = (label, units, copper, note) => {
    const element = node("div", "cost-layer");
    const amount = node("strong");
    amount.append(copper === null ? node("span", "dim", note) : money(Math.round(copper)));
    element.append(node("span", "", label), node("small", "", `${number(units)} units`), amount);
    return element;
  };
  const market = unitValue(item);
  layers.append(
    layer("TSM purchases", cost.trackedUnits, cost.trackedCost),
    layer("Your buy prices", cost.manualUnits, cost.manualCost),
    layer("No buy price (at market)", cost.estimatedUnits, cost.estimatedUnits && market !== null ? cost.estimatedUnits * market : cost.estimatedUnits ? null : 0, "no market price"));
  const children = [heading, layers];
  if (lots.length) {
    const table = createTable(["Qty", "Unit price", "Acquired", "Note", ""]);
    for (const lot of lots) {
      const row = node("tr");
      const price = node("td", "numeric");
      price.append(money(lot.unitPrice));
      const remove = node("button", "icon-button lot-delete", "\u00d7");
      remove.type = "button";
      remove.title = "Delete this buy price";
      remove.setAttribute("aria-label", `Delete lot of ${lot.quantity}`);
      remove.addEventListener("click", () => changeLot(item, fetch(`/api/lots/${lot.id}`, { method: "DELETE" })));
      const actions = node("td", "numeric");
      actions.append(remove);
      row.append(node("td", "numeric quantity", number(lot.quantity)), price,
        node("td", "freshness", lot.acquiredOn || "\u2014"), node("td", "lot-note", lot.note || ""), actions);
      table.tBodies[0].append(row);
    }
    const wrap = node("div", "table-wrap lot-table");
    wrap.append(table);
    children.push(wrap);
  }
  const form = node("form", "lot-form");
  const field = (label, input) => { const element = node("label", "", label); element.append(input); return element; };
  const quantity = node("input");
  Object.assign(quantity, { type: "number", min: 1, max: 1000000, required: true, value: Math.max(1, cost.estimatedUnits) });
  const price = node("input");
  Object.assign(price, { type: "text", required: true, placeholder: "e.g. 1g 50s or 1.5", autocomplete: "off" });
  const date = node("input");
  Object.assign(date, { type: "date", max: new Date().toISOString().slice(0, 10) });
  const note = node("input");
  Object.assign(note, { type: "text", maxLength: 200, placeholder: "Optional" });
  const submit = node("button", "button", "Add buy price");
  submit.type = "submit";
  const error = node("p", "lot-error");
  error.setAttribute("role", "alert");
  form.append(field("Quantity", quantity), field("Unit price", price), field("Bought on", date), field("Note", note), submit, error);
  form.addEventListener("submit", event => {
    event.preventDefault();
    const copper = parseMoney(price.value);
    if (copper === null) { error.textContent = "Enter a price like 1g 50s 25c, 75s, or 1.5 (gold)."; return; }
    changeLot(item, fetch("/api/lots", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({
      itemString: item.itemString, quantity: Number(quantity.value), unitPrice: copper, acquiredOn: date.value || null, note: note.value || null
    }) }), error);
  });
  children.push(node("p", "cost-help", "Held units use your most recent purchases first. TSM purchases count before your buy prices; units without either are valued at market."), form);
  section.replaceChildren(...children);
}

async function changeLot(item, pending, error) {
  return changeItem(item, pending, error, $("detail-cost"));
}

async function changeItem(item, pending, error, container) {
  for (const control of container.querySelectorAll("button, input")) control.disabled = true;
  try {
    const response = await pending;
    if (!response.ok) throw new Error(response.status === 400 ? "Check the values you entered." : "Could not save. Check database connectivity and retry.");
    await refresh();
    showItem(item);
  } catch (failure) {
    for (const control of container.querySelectorAll("button, input")) control.disabled = false;
    const target = error || container.querySelector(".lot-error");
    if (target) target.textContent = failure.message;
  }
}

async function loadPulse() {
  const version = ++state.pulseVersion;
  try {
    const data = await request(`/api/trades?days=30&character=${encodeURIComponent(state.character)}`);
    if (version !== state.pulseVersion) return;
    const metrics = [["Purchases", data.summary.bought], ["Sales", data.summary.sold], ["Trading cash flow", data.summary.sold - data.summary.bought]];
    $("overview-trade-metrics").replaceChildren(...metrics.map(([label, amount], index) => {
      const element = node("div", "trade-stat");
      const value = node("div");
      value.append(money(amount, index === 2));
      element.append(node("p", "", label), value);
      return element;
    }));
    const days = new Map(data.days.map(day => [day.day.slice(0, 10), day]));
    const max = Math.max(1, ...data.days.flatMap(day => [day.bought, day.sold]));
    const chart = [];
    for (let offset = 29; offset >= 0; offset--) {
      const date = new Date();
      date.setUTCHours(0, 0, 0, 0);
      date.setUTCDate(date.getUTCDate() - offset);
      const day = days.get(date.toISOString().slice(0, 10));
      const group = node("div", "chart-day");
      group.title = `${date.toISOString().slice(0, 10)} UTC: purchases ${((day?.bought || 0) / 10000).toFixed(4)}g, sales ${((day?.sold || 0) / 10000).toFixed(4)}g`;
      for (const kind of ["bought", "sold"]) {
        const bar = node("span", `chart-bar ${kind === "bought" ? "buy" : "sale"}`);
        bar.style.height = `${(day?.[kind] || 0) / max * 95}%`;
        group.append(bar);
      }
      chart.push(group);
    }
    $("chart").replaceChildren(...chart);
  } catch {
    if (version === state.pulseVersion) {
      $("overview-trade-metrics").replaceChildren(node("p", "muted", "Trading records could not be loaded. Refresh to retry."));
      $("chart").replaceChildren();
    }
  }
}

async function loadTrades() {
  const version = ++state.tradeVersion;
  $("trades-error").hidden = true;
  $("prev").disabled = $("next").disabled = true;
  $("trades-table").replaceChildren(node("div", "empty", "Loading transactions..."));
  try {
    const data = await request(`/api/trades?days=${$("days").value}&kind=${$("kind").value}&character=${encodeURIComponent(state.character)}&page=${state.page}`);
    if (version !== state.tradeVersion) return;
    const summary = data.summary;
    const cashFlow = summary.sold + summary.income - summary.bought - summary.expense;
    $("ledger-metrics").replaceChildren(
      metric("Purchases", money(summary.bought), "Recorded cost of items bought", "\u2198"),
      metric("Sales", money(summary.sold), "Recorded proceeds of items sold", "\u2197"),
      metric("Net cash flow", money(cashFlow, true), "Includes other income and expenses; not profit", "\u21c4"),
      metric("Failed auction units", number(summary.expired + summary.cancelled), `${number(summary.expired)} expired \u00b7 ${number(summary.cancelled)} cancelled`, "\u25f7")
    );
    $("trade-count").textContent = `${number(summary.events)} events`;
    $("page-label").textContent = `Page ${number(data.page)} of ${number(Math.max(1, Math.ceil(summary.events / data.pageSize)))}`;
    $("prev").disabled = data.page <= 1;
    $("next").disabled = data.page * data.pageSize >= summary.events;
    if (!data.events.length) {
      $("trades-table").replaceChildren(empty("No trading records in this view", "Try a longer date range or another filter. New transactions appear after TSM saves and the watcher imports them."));
      return;
    }
    const table = createTable(["Event", "Item / type", "Character / source", "Quantity", "Unit price", "Amount", "When"]);
    for (const event of data.events) {
      const row = node("tr");
      const kind = node("td");
      kind.append(node("span", `event-badge ${event.kind}`, kinds[event.kind]));
      const item = node("td");
      if (event.entityType) {
        const object = { ...event };
        const cell = itemCell(object);
        if (event.name) cell.querySelector(".item-name").textContent = event.name;
        item.append(cell);
      } else item.append(node("span", "", event.itemString || "\u2014"));
      const character = node("td", "date-cell", event.character);
      character.append(node("small", "", [event.source, event.otherPlayer].filter(Boolean).join(" \u00b7 ") || "\u2014"));
      const unit = node("td", "numeric");
      unit.append(money(event.unitPrice));
      const amount = node("td", "numeric");
      amount.append(["expired", "cancelled"].includes(event.kind) ? document.createTextNode("\u2014")
        : money(["buy", "expense"].includes(event.kind) ? -event.amount : event.amount, true));
      const date = new Date(event.occurredAt);
      const when = node("td", "date-cell", date.toLocaleDateString(undefined, { month: "short", day: "numeric", year: "numeric" }));
      when.append(node("small", "", date.toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit" })));
      row.append(kind, item, character, node("td", "numeric quantity", event.quantity === null ? "\u2014" : number(event.quantity)), unit, amount, when);
      table.tBodies[0].append(row);
    }
    $("trades-table").replaceChildren(table);
  } catch (error) {
    if (version !== state.tradeVersion) return;
    $("trades-error").textContent = error.message;
    $("trades-error").hidden = false;
    $("trades-table").replaceChildren(empty("Trading data unavailable", "Refresh to retry."));
    $("ledger-metrics").replaceChildren();
    $("trade-count").textContent = "Unavailable";
    $("page-label").textContent = "";
  }
}

$("refresh").addEventListener("click", refresh);
$("character").addEventListener("change", () => {
  state.character = $("character").value;
  state.page = 1;
  render();
  loadPulse();
  if (state.tab === "trading") loadTrades();
});
$("search").addEventListener("input", renderInventory);
$("sort").addEventListener("change", renderInventory);
$("items-mode").addEventListener("click", () => { state.mode = "items"; renderInventory(); });
$("locations-mode").addEventListener("click", () => { state.mode = "locations"; renderInventory(); });
for (const id of ["days", "kind"]) $(id).addEventListener("change", () => { state.page = 1; loadTrades(); });
$("prev").addEventListener("click", () => { state.page = Math.max(1, state.page - 1); loadTrades(); });
$("next").addEventListener("click", () => { state.page++; loadTrades(); });
$("close-dialog").addEventListener("click", () => $("item-dialog").close());
$("item-dialog").addEventListener("click", event => { if (event.target === $("item-dialog")) $("item-dialog").close(); });
window.addEventListener("hashchange", route);
route();
refresh();
