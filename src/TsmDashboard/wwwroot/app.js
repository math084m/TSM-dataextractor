"use strict";

const $ = id => document.getElementById(id);
const labels = { bags: "Bags", bank: "Bank", mail: "Mail", auctions: "Auctions" };
const vaults = { bags: "Bags", bank: "Bank", mail: "Mail" };
const symbols = { bags: "\u25a7", bank: "\u25c8", mail: "\u2709", auctions: "\u2696" };
const kinds = { buy: "Purchase", sale: "Sale", expired: "Expired", cancelled: "Cancelled", income: "Income", expense: "Expense" };
const state = { data: null, prices: new Map(), character: "", location: "", mode: "items", page: 1, tab: "overview", pulseVersion: 0, tradeVersion: 0, trackedMode: "tracked", untrackedPage: 1, untrackedVersion: 0,
  sorts: { inventory: { key: "value", dir: "desc" }, auctions: { key: "value", dir: "desc" }, tracked: { key: "name", dir: "asc" },
    untracked: { key: "gold", dir: "desc" }, trades: { key: "when", dir: "desc" }, risk: { key: "value", dir: "desc" }, trading: { key: "status", dir: "desc" } } };
// Columns that sort A-Z first; every other column starts highest/newest first.
const ascendingFirst = new Set(["name", "item", "character", "note", "kind"]);

// Stable sort by one accessor; missing values always go last.
function sortRows(rows, sort, accessors) {
  const value = accessors[sort.key];
  if (!value) return rows;
  const factor = sort.dir === "asc" ? 1 : -1;
  return rows.sort((a, b) => {
    const x = value(a), y = value(b);
    const missingX = x === null || x === undefined || Number.isNaN(x), missingY = y === null || y === undefined || Number.isNaN(y);
    if (missingX || missingY) return missingX - missingY;
    return (typeof x === "string" ? x.localeCompare(y, undefined, { sensitivity: "base" }) : x - y) * factor;
  });
}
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
  const price = priceFor(item)?.marketValue ?? item.marketValue;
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
  const tabs = ["overview", "inventory", "auctions", "risk", "trading", "tracked", "deals"];
  state.tab = tabs.includes(tab) ? tab : "overview";
  for (const name of tabs) $(`${name}-page`).hidden = name !== state.tab;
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
    risk: ["Risk & selling", "KNOW YOUR EXPOSURE", "What could hurt, and what to post.", "Concentration, liquidity and price risk on what you hold, with a posting price per item."],
    trading: ["Trading ledger", "FOLLOW THE GOLD", "The story behind your gold.", "Purchases, sales, and the details that matter."],
    tracked: ["Tracked items", "CHOOSE WHAT TO WATCH", "Your watchlist.", "Items whose 2-hour realm price history is kept."],
    deals: ["Market analysis", "BUY THE DIP, SELL THE TARGET", "Trade signals.", "Tracked items in a confirmed dip, sized to your gold, plus what fired while you were away."]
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
    loadTrading();
    await Promise.all([loadPulse(), loadWhitelist()]);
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
  renderRisk();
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
  const items = [...byItem.values()].sort((a, b) => itemName(a).localeCompare(itemName(b)));
  for (const item of items) {
    item.price = unitValue(item);
    item.sellable = Object.entries(item.locations).reduce((sum, [location, quantity]) => sum + quantity * sellableShare(item, location), 0);
    item.value = item.price === null ? null : Math.round(item.price * item.sellable);
    item.basis = unitCost(item);
    item.gain = item.price === null || !item.basis ? null : Math.round((item.price - item.basis.value) * item.sellable);
  }
  sortRows(items, state.sorts.inventory, {
    name: itemName, bags: item => item.locations.bags || 0, bank: item => item.locations.bank || 0, mail: item => item.locations.mail || 0,
    total: item => item.quantity, unit: item => item.price, value: item => item.value, cost: item => item.basis?.value, gain: item => item.gain
  });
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
    const table = createTable(["Item", "Bags", "Bank", "Mail", "Total", "Market / unit", "Stock value", "Cost / unit", "Unrealized"],
      { name: "inventory", keys: ["name", "bags", "bank", "mail", "total", "unit", "value", "cost", "gain"], onSort: renderInventory });
    for (const item of items) {
      const row = node("tr");
      const cell = node("td");
      cell.append(itemCell(item));
      row.append(cell);
      for (const location of Object.keys(vaults)) row.append(node("td", `numeric${item.locations[location] ? "" : " dim"}`, item.locations[location] ? number(item.locations[location]) : "\u2014"));
      row.append(node("td", "numeric quantity", number(item.quantity)));
      const unit = node("td", "numeric");
      const value = node("td", "numeric");
      unit.append(money(item.price));
      value.append(money(item.value));
      const basis = item.basis;
      const costCell = node("td", "numeric cost-cell");
      costCell.append(money(basis ? Math.round(basis.value) : null));
      if (basis?.cost.estimatedUnits) {
        const flag = node("span", "cost-flag", "est.");
        flag.title = `${number(basis.cost.estimatedUnits)} of ${number(basis.cost.held)} units have no recorded buy price${basis.partial ? " or market price" : " and are valued at market"}. Open the item to add one.`;
        costCell.append(flag);
      }
      const gain = node("td", "numeric");
      gain.append(item.gain === null ? money(null) : money(item.gain, true));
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
  const rowValue = item => { const price = unitValue(item); return price === null ? null : price * item.quantity; };
  rows.sort((a, b) => itemName(a).localeCompare(itemName(b)) || a.character.localeCompare(b.character));
  sortRows(rows, state.sorts.auctions, {
    name: itemName, character: item => item.character, quantity: item => item.quantity, unit: unitValue, value: rowValue,
    saved: item => new Date(item.savedAt).getTime()
  });
  $("auction-meta").textContent = `${number(rows.length)} listings grouped by item and character \u00b7 ${state.character || "all characters"}`;
  if (!rows.length) $("auction-table").replaceChildren(empty("No active auctions", "Nothing listed in the saved caches. Post on the Auction House, then /reload or log out so TSM saves."));
  else {
    const table = createTable(["Item", "Character", "Quantity", "Market / unit", "Market value", "Cache saved"],
      { name: "auctions", keys: ["name", "character", "quantity", "unit", "value", "saved"], onSort: renderAuctions });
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

// sort = { name: key in state.sorts, keys: sort key per header (null = not sortable), onSort: re-render callback }.
function createTable(headers, sort) {
  const table = node("table");
  const head = node("thead");
  const row = node("tr");
  for (let index = 0; index < headers.length; index++) {
    const th = node("th", /Count|Bags|Bank|Mail|Auctions|Total|Market|Stock value|Amount|Quantity|Unit price|Cost|Unrealized|Qty|buyout|Sold|Sale rate|gold\/day|trend|^Buy$|Sell estimate|Deposit risk|Profit|ROI|Confidence|^Units$|^Share$|EU demand|Cheapest|Post at|Net \/|vs cost|^Value$|Price now|Fair value|Buy \u2264|^24h$|^RSI$|^Price$/i.test(headers[index]) ? "numeric" : "");
    const key = sort?.keys[index];
    if (!key) {
      th.textContent = headers[index];
      row.append(th);
      continue;
    }
    const current = state.sorts[sort.name];
    const active = current.key === key;
    th.setAttribute("aria-sort", active ? (current.dir === "asc" ? "ascending" : "descending") : "none");
    const button = node("button", `sort-button${active ? " active" : ""}`, headers[index]);
    button.type = "button";
    button.title = `Sort by ${headers[index].toLowerCase()}`;
    button.append(node("span", "sort-indicator", active ? (current.dir === "asc" ? "\u25b2" : "\u25bc") : "\u2195"));
    button.addEventListener("click", () => {
      if (current.key === key) current.dir = current.dir === "asc" ? "desc" : "asc";
      else Object.assign(current, { key, dir: ascendingFirst.has(key) ? "asc" : "desc" });
      sort.onSort();
    });
    th.append(button);
    row.append(th);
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
  if (price?.priceSource === "region") {
    unit.append(node("small", "dim", " EU region"));
    unit.title = "Not in the latest realm scan; using the EU region market value.";
  }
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
  renderTrack(item);
  renderSoulbound(item);
  renderCost(item);
  if (!$("item-dialog").open) $("item-dialog").showModal();
  if ($("detail-history").dataset.itemId !== String(item.entityId) || $("detail-history").hidden) loadHistory(item);
}

const svgNode = (tag, attributes = {}) => {
  const element = document.createElementNS("http://www.w3.org/2000/svg", tag);
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  return element;
};
const shortMoney = copper => copper >= 10000 ? `${Number((copper / 10000).toFixed(copper >= 1000000 ? 0 : copper >= 100000 ? 1 : 2))}g`
  : copper >= 100 ? `${Math.round(copper / 100)}s` : `${Math.round(copper)}c`;
const shortDate = time => new Date(time).toLocaleDateString(undefined, { month: "short", day: "numeric" });
const median = values => {
  const sorted = [...values].sort((a, b) => a - b);
  const middle = Math.floor(sorted.length / 2);
  return sorted.length % 2 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
};

async function loadHistory(item) {
  const section = $("detail-history");
  section.dataset.itemId = String(item.entityId);
  if (item.entityType !== "item" || !Number.isSafeInteger(item.entityId) || item.entityId <= 0) {
    section.hidden = true;
    section.replaceChildren();
    return;
  }
  section.hidden = false;
  section.replaceChildren(node("p", "muted", "Loading price history\u2026"));
  try {
    const data = await request(`/api/items/${item.entityId}/history`);
    if (section.dataset.itemId !== String(item.entityId)) return;
    state.history = data;
    renderHistory();
  } catch {
    if (section.dataset.itemId === String(item.entityId)) section.replaceChildren(node("p", "muted", "Price history unavailable. Refresh to retry."));
  }
}

function renderHistory() {
  const data = state.history;
  const section = $("detail-history");
  const range = state.historyRange ?? 30;
  const since = range ? Date.now() - range * 86400000 : 0;
  const timed = list => list.map(point => ({ ...point, time: new Date(point.at).getTime() })).filter(point => point.time >= since)
    .sort((a, b) => a.time - b.time);
  const firstScan = data.scans.length ? new Date(data.scans[0].at).getTime() : Infinity;
  const realm = timed([...data.days.filter(day => new Date(day.at).getTime() < firstScan), ...data.scans]);
  const region = timed(data.region);
  const trades = timed(data.trades);

  const heading = node("div", "history-heading");
  heading.append(node("h3", "", "Price history"));
  const ranges = node("div", "segmented history-range");
  for (const [label, days] of [["7 days", 7], ["30 days", 30], ["All", 0]]) {
    const button = node("button", days === range ? "active" : "", label);
    button.type = "button";
    button.addEventListener("click", () => { state.historyRange = days; renderHistory(); });
    ranges.append(button);
  }
  heading.append(ranges);
  const children = [heading];
  if (!data.pricesAvailable) children.push(node("p", "muted", "Price database unavailable; showing only your trades."));

  const market = realm.filter(point => point.marketValue > 0);
  const buyouts = realm.filter(point => point.minBuyout > 0);
  if (market.length) {
    const typical = median(market.map(point => point.marketValue));
    const current = buyouts.at(-1);
    const stats = node("div", "history-stats");
    const stat = (label, value, extra) => {
      const element = node("span", "", `${label} `);
      element.append(value instanceof Node ? value : document.createTextNode(value));
      if (extra) element.append(extra);
      return element;
    };
    stats.append(stat("Median market", money(Math.round(typical))),
      stat("Low", money(Math.min(...market.map(point => point.marketValue)))),
      stat("High", money(Math.max(...market.map(point => point.marketValue)))));
    if (current) {
      const change = current.minBuyout / typical - 1;
      stats.append(stat("Latest lowest buyout", money(current.minBuyout),
        node("small", change < -0.1 ? "positive" : change > 0.1 ? "negative" : "dim", ` ${change >= 0 ? "+" : "\u2212"}${Math.abs(Math.round(change * 100))}% vs median`)));
    }
    children.push(stats);
  }

  const series = [
    { label: "Realm market", className: "market", points: market.map(point => [point.time, point.marketValue]) },
    { label: "Lowest buyout", className: "buyout", points: buyouts.map(point => [point.time, point.minBuyout]) },
    { label: "EU avg sale", className: "region", points: region.filter(point => point.avgSalePrice > 0).map(point => [point.time, point.avgSalePrice]) }
  ].filter(entry => entry.points.length);
  const markers = trades.map(trade => ({ time: trade.time, value: trade.unitPrice, className: trade.kind,
    label: `${trade.kind === "buy" ? "You bought" : "You sold"} ${number(trade.quantity)} @ ${shortMoney(trade.unitPrice)} \u00b7 ${dateTime(trade.time)}` }));
  if (!series.length && !markers.length) {
    children.push(empty("No price history yet", "Tracked items get a realm point every 2 hours; untracked items only keep the newest scan."));
    section.replaceChildren(...children);
    return;
  }
  children.push(timeChart({ series, markers, format: shortMoney, label: "Price history chart" }));
  const legend = node("div", "history-legend");
  for (const entry of series) legend.append(node("span", `legend-line ${entry.className}`, entry.label));
  if (markers.some(marker => marker.className === "buy")) legend.append(node("span", "legend-dot buy", "Your buys"));
  if (markers.some(marker => marker.className === "sale")) legend.append(node("span", "legend-dot sale", "Your sales"));
  children.push(legend);

  const sold = region.filter(point => point.soldPerDay !== null);
  if (sold.length) {
    children.push(node("h4", "history-subtitle", "EU region sold per day"));
    children.push(timeChart({ bars: sold.map(point => [point.time, Number(point.soldPerDay)]), format: value => number(Math.round(value)),
      height: 90, label: "Region units sold per day chart" }));
  }
  if (!data.scans.length && !data.days.length) children.push(node("p", "cost-help", "No realm history stored for this item. Track it to keep a 2-hour price history."));
  section.replaceChildren(...children);
}

// Minimal SVG time chart: line series, point markers, or bars sharing one time axis, with a hover readout.
function timeChart({ series = [], markers = [], bars = null, format, height = 180, label }) {
  const width = 640, pad = { left: 52, right: 10, top: 10, bottom: 20 };
  const points = [...series.flatMap(entry => entry.points), ...markers.map(marker => [marker.time, marker.value]), ...(bars || [])];
  let [t0, t1] = [Math.min(...points.map(p => p[0])), Math.max(...points.map(p => p[0]))];
  if (t0 === t1) { t0 -= 43200000; t1 += 43200000; }
  let [v0, v1] = bars ? [0, Math.max(...bars.map(p => p[1]))] : [Math.min(...points.map(p => p[1])), Math.max(...points.map(p => p[1]))];
  if (!bars) { const spread = (v1 - v0) || v1 * 0.2 || 1; v0 = Math.max(0, v0 - spread * 0.1); v1 += spread * 0.1; }
  if (v1 === v0) v1 = v0 + 1;
  const x = time => pad.left + (time - t0) / (t1 - t0) * (width - pad.left - pad.right);
  const y = value => pad.top + (1 - (value - v0) / (v1 - v0)) * (height - pad.top - pad.bottom);
  const svg = svgNode("svg", { viewBox: `0 0 ${width} ${height}`, class: "history-chart", role: "img", "aria-label": label });
  for (let index = 0; index <= 3; index++) {
    const value = v0 + (v1 - v0) * index / 3;
    svg.append(svgNode("line", { x1: pad.left, x2: width - pad.right, y1: y(value), y2: y(value), class: "grid" }));
    const text = svgNode("text", { x: pad.left - 6, y: y(value) + 3, class: "axis", "text-anchor": "end" });
    text.textContent = format(value);
    svg.append(text);
  }
  for (let index = 0; index <= 3; index++) {
    const time = t0 + (t1 - t0) * index / 3;
    const text = svgNode("text", { x: x(time), y: height - 5, class: "axis", "text-anchor": index === 0 ? "start" : index === 3 ? "end" : "middle" });
    text.textContent = t1 - t0 < 4 * 86400000
      ? new Date(time).toLocaleString(undefined, { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" }) : shortDate(time);
    svg.append(text);
  }
  if (bars) {
    const barWidth = Math.max(2, Math.min(14, (width - pad.left - pad.right) / Math.max(bars.length, 1) * 0.6));
    for (const [time, value] of bars) {
      const bar = svgNode("rect", { x: x(time) - barWidth / 2, y: y(value), width: barWidth, height: Math.max(0, y(0) - y(value)), class: "bar" });
      bar.append(svgNode("title"));
      bar.lastChild.textContent = `${shortDate(time)}: ${format(value)}`;
      svg.append(bar);
    }
    return svg;
  }
  for (const entry of series) {
    if (entry.points.length === 1) svg.append(svgNode("circle", { cx: x(entry.points[0][0]), cy: y(entry.points[0][1]), r: 3, class: `point ${entry.className}` }));
    else svg.append(svgNode("path", { d: entry.points.map(([time, value], index) => `${index ? "L" : "M"}${x(time).toFixed(1)},${y(value).toFixed(1)}`).join(""), class: `series ${entry.className}` }));
  }
  for (const marker of markers) {
    const dot = svgNode("circle", { cx: x(marker.time), cy: y(marker.value), r: 4, class: `marker ${marker.className}` });
    dot.append(svgNode("title"));
    dot.lastChild.textContent = marker.label;
    svg.append(dot);
  }
  const cursor = svgNode("line", { y1: pad.top, y2: height - pad.bottom, class: "cursor", visibility: "hidden" });
  svg.append(cursor);
  const wrap = node("div", "history-chart-wrap");
  const readout = node("div", "history-readout", "Hover the chart for values.");
  const times = [...new Set(series.flatMap(entry => entry.points.map(p => p[0])))].sort((a, b) => a - b);
  svg.addEventListener("mousemove", event => {
    if (!times.length) return;
    const box = svg.getBoundingClientRect();
    const time = t0 + ((event.clientX - box.left) / box.width * width - pad.left) / (width - pad.left - pad.right) * (t1 - t0);
    const nearest = times.reduce((best, candidate) => Math.abs(candidate - time) < Math.abs(best - time) ? candidate : best, times[0]);
    cursor.setAttribute("x1", x(nearest));
    cursor.setAttribute("x2", x(nearest));
    cursor.setAttribute("visibility", "visible");
    const parts = [node("strong", "", dateTime(nearest))];
    for (const entry of series) {
      const point = entry.points.reduce((best, candidate) => Math.abs(candidate[0] - nearest) < Math.abs(best[0] - nearest) ? candidate : best);
      if (Math.abs(point[0] - nearest) > 36 * 3600000) continue;
      const part = node("span", `readout ${entry.className}`, `${entry.label} `);
      part.append(money(point[1]));
      parts.push(part);
    }
    readout.replaceChildren(...parts);
  });
  svg.addEventListener("mouseleave", () => cursor.setAttribute("visibility", "hidden"));
  wrap.append(svg, readout);
  return wrap;
}

function isTracked(itemId) {
  return state.whitelist ? state.whitelist.items.some(entry => entry.itemId === itemId) : null;
}

function renderTrack(item) {
  const section = $("detail-track");
  const tracked = isTracked(item.entityId);
  if (item.entityType !== "item" || !Number.isSafeInteger(item.entityId) || item.entityId <= 0 || tracked === null) {
    section.replaceChildren();
    section.hidden = true;
    return;
  }
  section.hidden = false;
  const label = node("label", "bound-toggle");
  const toggle = node("input");
  toggle.type = "checkbox";
  toggle.checked = tracked;
  const text = node("span");
  text.append(node("strong", "", "\u2605 Track price history"), node("small", "", tracked
    ? "On your whitelist: 2-hour realm price history is kept."
    : state.whitelist.enabled ? "Not tracked: only the newest realm scan is kept." : "Not tracked. Filtering is off, so history is still kept for now."));
  label.append(toggle, text);
  const error = node("p", "lot-error");
  error.setAttribute("role", "alert");
  toggle.addEventListener("change", async () => {
    if (!toggle.checked && !await confirmAction("Stop tracking this item?",
      `${itemName(item)} will no longer get 2-hour realm price history. History already stored is kept, and the newest scan and region data still cover it.`,
      "Stop tracking")) {
      toggle.checked = true;
      return;
    }
    changeItem(item, fetch(`/api/whitelist/items/${item.entityId}`, { method: toggle.checked ? "PUT" : "DELETE" }), error, section);
  });
  section.replaceChildren(label, error);
}

// Styled confirmation on top of any open dialog. Resolves true only when the user confirms.
function confirmAction(title, message, confirmLabel) {
  const dialog = $("confirm-dialog");
  $("confirm-title").textContent = title;
  $("confirm-message").textContent = message;
  $("confirm-ok").textContent = confirmLabel;
  dialog.returnValue = "";
  dialog.showModal();
  $("confirm-cancel").focus();
  return new Promise(resolve => dialog.addEventListener("close", () => resolve(dialog.returnValue === "ok"), { once: true }));
}

async function loadWhitelist() {
  try {
    state.whitelist = await request("/api/whitelist");
    $("tracked-count").textContent = number(state.whitelist.items.length);
  } catch {
    state.whitelist = null;
    $("tracked-count").textContent = "?";
  }
  renderTracked();
  if (state.trackedMode === "untracked") loadUntracked();
}

function setTrackedMode(mode) {
  state.trackedMode = mode;
  state.untrackedPage = 1;
  $("tracked-mode").classList.toggle("active", mode === "tracked");
  $("untracked-mode").classList.toggle("active", mode === "untracked");
  $("tracked-add").hidden = mode !== "tracked";
  $("untracked-pagination").hidden = mode !== "untracked";
  $("tracked-search").placeholder = mode === "tracked" ? "Search tracked items or notes..." : "Search all other items by name or ID...";
  if (mode === "tracked") renderTracked();
  else loadUntracked();
}

const amountCell = copper => { const cell = node("td", "numeric"); cell.append(money(copper)); return cell; };
const salesCells = entry => [
  node("td", "numeric quantity", entry.soldPerDay === null ? "\u2014" : number(Math.round(entry.soldPerDay * 10) / 10)),
  node("td", "numeric", entry.saleRate === null ? "\u2014" : `${Math.round(entry.saleRate * 100)}%`)];
// Realm min buyout per scan over the last 48 hours as a sparkline plus the 48h change; within ±3% counts as flat.
function trendCell(entry) {
  const cell = node("td", "numeric trend-cell");
  const values = entry.trend || [];
  if (entry.trendChange === null || entry.trendChange === undefined) {
    cell.append(node("span", "trend-empty", "\u2014"));
    cell.title = "Needs at least two realm scans";
    return cell;
  }
  const change = entry.trendChange;
  const direction = change >= 0.03 ? "up" : change <= -0.03 ? "down" : "flat";
  const width = 54, height = 18, low = Math.min(...values), high = Math.max(...values);
  const points = values.map((value, index) => `${(index / (values.length - 1) * width).toFixed(1)},${
    (high === low ? height / 2 : 2 + (1 - (value - low) / (high - low)) * (height - 4)).toFixed(1)}`).join(" ");
  const svg = svgNode("svg", { viewBox: `0 0 ${width} ${height}`, width, height, class: "sparkline", "aria-hidden": "true" });
  svg.append(svgNode("polyline", { points, fill: "none", "stroke-width": "1.5", "stroke-linejoin": "round", "stroke-linecap": "round" }));
  const percent = `${change > 0 ? "+" : ""}${(change * 100).toFixed(Math.abs(change) < 0.1 ? 1 : 0)}%`;
  const label = node("span", `trend-badge ${direction}`, `${direction === "up" ? "\u25b2" : direction === "down" ? "\u25bc" : "\u25ac"} ${percent}`);
  cell.classList.add(direction);
  cell.title = `Min buyout ${shortMoney(values[0])} \u2192 ${shortMoney(values[values.length - 1])} since ${dateTime(entry.trendStart)} (${values.length} scans)`;
  cell.append(svg, label);
  return cell;
}
const marketItemCell = entry => itemCell({ itemString: `i:${entry.itemId}`, entityType: "item", entityId: entry.itemId, name: entry.name,
  marketValue: entry.realmMarketValue ?? entry.regionMarketValue ?? undefined });

const riskLimits = { reserve: 0.25, concentration: 0.1, demand: 0.25, falling: -0.1 };

// Sellable holdings per item string with exposure, liquidity, trend and the server's posting advice.
function riskPositions() {
  const byItem = new Map();
  for (const row of stockRows()) {
    if (!byItem.has(row.itemString)) byItem.set(row.itemString, { ...row, quantity: 0, listed: 0, sellable: 0 });
    const position = byItem.get(row.itemString);
    position.quantity += row.quantity;
    if (row.location === "auctions") position.listed += row.quantity;
    position.sellable += row.quantity * sellableShare(row, row.location);
  }
  const positions = [...byItem.values()].filter(position => position.sellable > 0);
  for (const position of positions) {
    const price = priceFor(position);
    position.price = unitValue(position);
    position.value = position.price === null ? null : Math.round(position.price * position.sellable);
    position.advice = price?.advice ?? null;
    position.soldPerDay = price?.soldPerDay ?? null;
    position.trendChange = price?.trendChange ?? null;
    position.demand = position.soldPerDay ? position.sellable / position.soldPerDay : null;
    position.basis = unitCost(position);
    position.margin = position.advice?.netAfterCut != null && position.basis ? position.advice.netAfterCut - position.basis.value : null;
  }
  const holdings = positions.reduce((sum, position) => sum + (position.value || 0), 0);
  for (const position of positions) {
    position.share = holdings && position.value !== null ? position.value / holdings : null;
    position.flags = [];
    if (position.share >= riskLimits.concentration) position.flags.push(["concentrated", "Concentrated", `${Math.round(position.share * 100)}% of your item value`]);
    if (position.demand >= riskLimits.demand) position.flags.push(["slow", "Slow to sell", `You hold ${Math.round(position.demand * 100)}% of a full day of EU-wide sales`]);
    if (position.soldPerDay === null && position.value) position.flags.push(["unknown", "No sales data", "No EU sales data: liquidity unknown"]);
    if (position.trendChange !== null && position.trendChange <= riskLimits.falling) position.flags.push(["falling", "Falling", `Realm min buyout ${Math.round(position.trendChange * 100)}% over 48 hours`]);
    if (position.margin !== null && position.margin < -0.01 * position.basis.value) position.flags.push(["loss", "Below cost", "Posting price after the 5% cut is more than 1% under your cost basis"]);
    if (position.advice?.action === "hold") position.flags.push(["hold", "Undercut", position.advice.reason]);
  }
  return { positions, holdings };
}

function renderRisk() {
  if (!state.data) return;
  const { positions, holdings } = riskPositions();
  const gold = liquidGold();
  const worth = holdings + gold.copper;
  const goldShare = worth ? gold.copper / worth : 0;
  const atRisk = positions.filter(position => position.flags.some(([kind]) => kind !== "concentrated"));
  const atRiskValue = atRisk.reduce((sum, position) => sum + (position.value || 0), 0);
  const largest = positions.reduce((best, position) => (position.share ?? 0) > (best?.share ?? 0) ? position : best, null);
  const postable = positions.filter(position => position.advice?.action === "post");
  const postValue = postable.reduce((sum, position) => sum + position.advice.netAfterCut * Math.max(0, position.sellable - position.listed), 0);
  $("risk-count").textContent = number(atRisk.length);
  $("risk-metrics").replaceChildren(
    metric("Liquid gold share", gold.known ? `${Math.round(goldShare * 100)}%` : "\u2014",
      gold.known ? `${goldShare >= riskLimits.reserve ? "Above" : "Below"} the 25% reserve \u00b7 ${shortMoney(gold.copper)} gold vs ${shortMoney(holdings)} in items` : "No saved gold yet", "\u25c9"),
    metric("Largest position", largest ? `${Math.round(largest.share * 100)}%` : "\u2014",
      largest ? `${itemName(largest)} \u00b7 ${number(positions.filter(position => position.share >= riskLimits.concentration).length)} items over 10% of item value` : "No priced holdings", "\u25c8"),
    metric("Value with risk flags", money(atRiskValue),
      `${number(atRisk.length)} items slow, falling, undercut, below cost or without sales data`, "\u26a0"),
    metric("If you post the rest", money(postValue), "Unlisted sellable units at Post at, after the 5% cut, if all sell", "\u2696"));
  $("risk-meta").textContent = `${number(positions.length)} positions \u00b7 ${state.character || "all characters"}`;
  if (!positions.length) { $("risk-table").replaceChildren(empty("Nothing to assess", "No sellable items for this character.")); return; }

  const table = createTable(["Item", "Signal", "Units", "Value", "Share", "48h trend", "EU demand held", "Cheapest listing", "Post at", "Net / unit", "vs cost", "Risks"],
    { name: "risk", keys: ["name", "signal", "units", "value", "share", "trend", "demand", "cheapest", "post", "net", "margin", "risks"], onSort: renderRisk });
  const exitRank = { take: 5, spike: 4, stop: 3, time: 2, hold: 1 };
  for (const position of positions) position.exit = exitSignal(position);
  sortRows(positions, state.sorts.risk, {
    name: itemName, units: position => position.sellable, value: position => position.value, share: position => position.share,
    trend: position => position.trendChange, demand: position => position.demand, cheapest: position => position.advice?.competitor ?? null,
    post: position => position.advice?.postAt ?? null, net: position => position.advice?.netAfterCut ?? null, margin: position => position.margin,
    risks: position => position.flags.length || null, signal: position => exitRank[position.exit?.[0]] ?? null
  });
  for (const position of positions) {
    const row = node("tr");
    const name = node("td");
    name.append(itemCell(position));
    const units = node("td", "numeric quantity", number(Math.round(position.sellable * 100) / 100));
    units.title = `${number(position.quantity)} held${position.listed ? ` \u00b7 ${number(position.listed)} listed on the AH` : ""}${position.quantity > position.sellable ? ` \u00b7 ${number(Math.round((position.quantity - position.sellable) * 100) / 100)} soulbound` : ""}`;
    const trend = node("td", "numeric trend-cell");
    if (position.trendChange === null) trend.append(node("span", "trend-empty", "\u2014"));
    else {
      const change = position.trendChange, direction = change >= 0.03 ? "up" : change <= -0.03 ? "down" : "flat";
      trend.append(node("span", `trend-badge ${direction}`, `${direction === "up" ? "\u25b2" : direction === "down" ? "\u25bc" : "\u25ac"} ${change > 0 ? "+" : ""}${(change * 100).toFixed(1)}%`));
    }
    const demand = node("td", `numeric${position.demand >= riskLimits.demand ? " risk-text" : ""}`,
      position.demand === null ? "\u2014" : `${position.demand < 0.01 ? "<1" : Math.round(position.demand * 100)}%`);
    if (position.soldPerDay) demand.title = `${number(Math.round(position.soldPerDay * 10) / 10)} sold per day across EU`;
    const post = node("td", "numeric");
    const advice = position.advice;
    if (advice?.action === "post") post.append(money(advice.postAt));
    else if (advice?.action === "hold") post.append(node("span", "hold-badge", "Hold"));
    else post.append(money(null));
    if (advice) post.title = `${advice.reason}${advice.fair ? `\nFair value ${shortMoney(advice.fair)} \u00b7 floor ${shortMoney(advice.floor)}` : ""}`;
    const margin = node("td", "numeric");
    margin.append(position.margin === null ? money(null) : money(Math.round(position.margin), true));
    if (position.basis) margin.title = `Cost basis ${shortMoney(Math.round(position.basis.value))} per unit`;
    const risks = node("td", "risk-flags");
    for (const [kind, label, title] of position.flags) {
      const flag = node("span", `risk-flag ${kind}`, label);
      flag.title = title;
      risks.append(flag);
    }
    const exit = node("td");
    if (position.exit) {
      const badge = node("span", `signal-badge ${position.exit[0]}`, position.exit[1]);
      badge.title = position.exit[2];
      exit.append(badge);
    } else exit.append(node("span", "trend-empty", "\u2014"));
    if (!position.exit) exit.title = "No recorded buy price: add one in the item breakdown to get exit signals";
    row.append(name, exit, units, amountCell(position.value), node("td", "numeric", position.share === null ? "\u2014" : `${(position.share * 100).toFixed(1)}%`),
      trend, demand, amountCell(advice?.competitor ?? null), post, amountCell(advice?.netAfterCut ?? null), margin, risks);
    table.tBodies[0].append(row);
  }
  $("risk-table").replaceChildren(table);
}

function reserveCopper() {
  const gold = Number($("trading-reserve").value);
  return Number.isFinite(gold) && gold >= 0 ? Math.round(gold * 10000) : 1500000;
}

async function loadTrading() {
  if (!state.data) return;
  const version = state.tradingVersion = (state.tradingVersion || 0) + 1;
  const liquid = liquidGold().copper;
  const equity = liquid + Math.round(riskPositions().holdings * 0.95);
  $("trading-error").hidden = true;
  try {
    const data = await request(`/api/trading?${new URLSearchParams({ liquid, equity, reserve: reserveCopper() })}`);
    if (version !== state.tradingVersion) return;
    state.trading = data;
    state.tradingSignals = new Map(data.signals.map(signal => [signal.itemId, signal]));
    $("deal-count").textContent = number(data.signals.filter(signal => signal.status === "buy").length);
    renderTrading();
    renderRisk();
  } catch (error) {
    if (version !== state.tradingVersion) return;
    $("trading-error").textContent = error.message;
    $("trading-error").hidden = false;
  }
}

const statusLabels = { buy: "Buy", watch: "Watch", neutral: "Neutral", warming: "Warming up", illiquid: "Illiquid", unlisted: "No listing", none: "No signal" };
const percent = (value, digits = 0) => value === null || value === undefined ? "\u2014" : `${value > 0 ? "+" : ""}${(value * 100).toFixed(digits)}%`;

function renderTrading() {
  const data = state.trading;
  if (!data) return;
  const budget = data.budget;
  const counts = data.signals.reduce((all, signal) => ({ ...all, [signal.status]: (all[signal.status] || 0) + 1 }), {});
  const allocated = data.signals.filter(signal => signal.status === "buy").reduce((sum, signal) => sum + signal.quantity * signal.limitPrice, 0);
  $("trading-metrics").replaceChildren(
    metric("Spendable gold", money(data.spendable), `${shortMoney(budget.liquid)} liquid \u2212 ${shortMoney(budget.reserve)} reserve${data.spendable ? "" : " \u00b7 sell first to free gold"}`, "\u25c9"),
    metric("Equity", money(budget.equity), "Liquid gold + holdings at market after the 5% cut; sizes risk per trade", "\u25c8"),
    metric("Buy signals", number(counts.buy || 0), `${shortMoney(allocated)} allocated \u00b7 ${number(counts.watch || 0)} on watch`, "\u2197"),
    metric("Warming up", number(counts.warming || 0), `Items with under ${data.settings.minScans} realm scans of history`, "\u231b"));
  const filter = state.signalFilter || "buy";
  for (const name of ["buy", "watch", "all"]) $(`signal-${name}`).classList.toggle("active", name === filter);
  const rows = data.signals.filter(signal => filter === "all" || signal.status === filter);
  $("trading-meta").textContent = `${number(rows.length)} of ${number(data.signals.length)} tracked items${data.scannedAt ? ` \u00b7 realm scan ${dateTime(data.scannedAt)}` : ""}`;
  if (!rows.length) {
    $("trading-table").replaceChildren(empty(filter === "buy" ? "No buy signals" : "Nothing on watch",
      filter === "buy" ? "No tracked item is in a confirmed dip right now. Check Watch, or come back after the next scan." : "No tracked item is far enough under fair value."));
  } else {
    const table = createTable(["Item", "Status", "Price now", "Fair value", "Buy \u2264", "Qty", "Exp. profit", "ROI", "24h", "48h trend", "RSI", "Why"],
      { name: "trading", keys: ["name", "status", "price", "fair", "limit", "qty", "profit", "roi", "d24", "d48", "rsi", null], onSort: renderTrading });
    const rank = { buy: 5, watch: 4, neutral: 3, warming: 2, unlisted: 1, illiquid: 0 };
    sortRows(rows, state.sorts.trading, {
      name: signal => signal.name || `Item #${signal.itemId}`, status: signal => rank[signal.status], price: signal => signal.indicators.price,
      fair: signal => signal.indicators.fair, limit: signal => signal.limitPrice, qty: signal => signal.quantity || null,
      profit: signal => signal.expectedProfit, roi: signal => signal.expectedRoi, d24: signal => signal.indicators.change24h,
      d48: signal => signal.indicators.change48h, rsi: signal => signal.indicators.rsi
    });
    for (const signal of rows) {
      const row = node("tr");
      const name = node("td");
      name.append(marketItemCell({ itemId: signal.itemId, name: signal.name, realmMarketValue: signal.indicators.fair }));
      const ind = signal.indicators;
      const trend = trendCell({ trend: signal.sparkline, trendChange: ind.change48h, trendStart: null });
      trend.title = trend.title.replace(/ since .*$/, " (48h, min buyout)");
      const status = node("td");
      status.append(node("span", `signal-badge ${signal.status}`, statusLabels[signal.status]));
      row.append(name, status, amountCell(ind.price), amountCell(ind.fair), amountCell(signal.limitPrice),
        node("td", "numeric quantity", signal.quantity ? number(signal.quantity) : "\u2014"), amountCell(signal.expectedProfit),
        node("td", "numeric", percent(signal.expectedRoi)), node("td", "numeric", percent(ind.change24h, 1)), trend,
        node("td", "numeric", ind.rsi === null ? "\u2014" : String(Math.round(ind.rsi))), node("td", "signal-why", signal.reasons.join(" \u00b7 ")));
      table.tBodies[0].append(row);
    }
    $("trading-table").replaceChildren(table);
  }

  $("log-count").textContent = `${number(data.log.length)} change${data.log.length === 1 ? "" : "s"}`;
  if (!data.log.length) {
    $("trading-log").replaceChildren(empty("Quiet market", "No buy or watch signals started or ended in the last 48 hours."));
    return;
  }
  const log = createTable(["When", "Item", "Signal", "Price", "Fair value"]);
  for (const event of data.log) {
    const row = node("tr");
    const item = node("td");
    item.append(marketItemCell({ itemId: event.itemId, name: event.name, realmMarketValue: event.fair }));
    const change = node("td");
    change.append(node("span", `signal-badge ${event.from}`, statusLabels[event.from]), " \u2192 ", node("span", `signal-badge ${event.to}`, statusLabels[event.to]));
    row.append(node("td", "date-cell", dateTime(event.at)), item, change, amountCell(event.price), amountCell(event.fair));
    log.tBodies[0].append(row);
  }
  $("trading-log").replaceChildren(log);
}

// Exit rule for a held position: take profit, sell into a spike, stop loss, time stop, else hold.
function exitSignal(position) {
  const settings = state.trading?.settings;
  const basis = position.basis;
  if (!settings || !basis || basis.cost.estimatedUnits >= basis.cost.held) return null;
  const cost = basis.value, net = position.advice?.netAfterCut ?? null;
  const indicators = state.tradingSignals?.get(position.entityId)?.indicators;
  const stop = indicators?.stopLoss ?? settings.stopLoss;
  const days = basis.cost.heldSince ? (Date.now() - new Date(basis.cost.heldSince).getTime()) / 86400000 : null;
  const levels = `Target ${shortMoney(Math.ceil(cost * (1 + settings.targetRoi)))} net \u00b7 stop ${shortMoney(Math.floor(cost * (1 - stop)))} net`;
  if (net !== null && net >= cost * (1 + settings.targetRoi)) return ["take", "Take profit", `Net ${shortMoney(net)} is \u2265 ${Math.round(settings.targetRoi * 100)}% over cost. ${levels}`];
  if (net !== null && indicators?.upper && indicators.price >= indicators.upper && net > cost) return ["spike", "Sell spike", `Price is above the upper band (${shortMoney(indicators.upper)}). ${levels}`];
  if (net !== null && net <= cost * (1 - stop)) return ["stop", "Stop loss", `Net ${shortMoney(net)} is ${Math.round(stop * 100)}%+ under cost. ${levels}`];
  if (days !== null && days >= settings.timeStopDays) return ["time", "Time stop", `Held ${Math.floor(days)} days without reaching target. Reprice at Post at or exit. ${levels}`];
  return ["hold", "Hold", `${levels}${days !== null ? ` \u00b7 held ${Math.floor(days)}d of ${settings.timeStopDays}` : ""}`];
}
async function loadUntracked() {
  const version = ++state.untrackedVersion;
  $("untracked-prev").disabled = $("untracked-next").disabled = true;
  try {
    const sort = state.sorts.untracked;
    const data = await request(`/api/items/untracked?page=${state.untrackedPage}&sort=${sort.key}&dir=${sort.dir}&search=${encodeURIComponent($("tracked-search").value.trim().slice(0, 100))}`);
    if (version !== state.untrackedVersion || state.trackedMode !== "untracked") return;
    const pages = Math.max(1, Math.ceil(data.total / data.pageSize));
    $("tracked-meta").textContent = `${number(data.total)} item${data.total === 1 ? "" : "s"} not tracked`;
    $("untracked-page").textContent = `Page ${number(data.page)} of ${number(pages)}`;
    $("untracked-prev").disabled = data.page <= 1;
    $("untracked-next").disabled = data.page >= pages;
    if (!data.items.length) { $("tracked-table").replaceChildren(empty("No matches", "Try another name or item ID.")); return; }
    const table = createTable(["Item", "Realm market", "Realm min buyout", "Region market", "Sold/day", "Sale rate", "EU gold/day"],
      { name: "untracked", keys: ["name", "realm", "min", "region", "sold", "rate", "gold"], onSort: () => { state.untrackedPage = 1; loadUntracked(); } });
    for (const entry of data.items) {
      const row = node("tr");
      const name = node("td");
      name.append(marketItemCell(entry));
      row.append(name, amountCell(entry.realmMarketValue), amountCell(entry.realmMinBuyout), amountCell(entry.regionMarketValue),
        ...salesCells(entry), amountCell(entry.goldPerDay || null));
      table.tBodies[0].append(row);
    }
    $("tracked-table").replaceChildren(table);
  } catch {
    if (version !== state.untrackedVersion) return;
    $("tracked-meta").textContent = "";
    $("tracked-table").replaceChildren(empty("Items unavailable", "The price database could not be read. Refresh to retry."));
  }
}

function renderTracked() {
  const data = state.whitelist;
  $("tracked-status").classList.toggle("on", !!data?.enabled);
  if (!data) {
    $("tracked-status").textContent = "Unavailable";
    $("tracked-switch").replaceChildren(empty("Tracked items unavailable", "The price database could not be read. Refresh to retry."));
    $("tracked-meta").textContent = "";
    $("tracked-table").replaceChildren();
    return;
  }
  $("tracked-status").textContent = data.enabled ? "Filtering on" : "Filtering off";
  const label = node("label", "bound-toggle");
  const toggle = node("input");
  toggle.type = "checkbox";
  toggle.checked = data.enabled;
  const text = node("span");
  text.append(node("strong", "", "Only keep realm price history for tracked items"),
    node("small", "", `${number(data.items.length)} tracked \u00b7 last changed ${dateTime(data.updatedAt)}`));
  label.append(toggle, text);
  const error = node("p", "lot-error");
  error.setAttribute("role", "alert");
  toggle.addEventListener("change", async () => {
    if (!toggle.checked && !await confirmAction("Turn whitelist filtering off?",
      "From the next import, 2-hour realm price history is stored for every item again (about 375 MB per 30 days). This also applies to the shared price database.",
      "Turn off")) {
      toggle.checked = true;
      return;
    }
    changeWhitelist(fetch("/api/whitelist/settings", {
      method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ enabled: toggle.checked }) }), error, $("tracked-switch"));
  });
  $("tracked-switch").replaceChildren(label, error);
  if (state.trackedMode === "untracked") return;

  const query = $("tracked-search").value.trim().toLowerCase();
  const rows = data.items.filter(entry => !query || `${entry.name || ""} ${entry.note || ""} ${entry.itemId}`.toLowerCase().includes(query));
  $("tracked-meta").textContent = `${number(rows.length)} of ${number(data.items.length)} tracked items`;
  if (!rows.length) {
    $("tracked-table").replaceChildren(data.items.length ? empty("No matches", "Try another search.")
      : empty("No tracked items", "Add an item ID above, or use Track price history in an item breakdown."));
    return;
  }
  const table = createTable(["Item", "Note", "Realm market", "Realm min buyout", "24h", "48h trend", "Region market", "Sold/day", "Sale rate"],
    { name: "tracked", keys: ["name", "note", "realm", "min", "d24", "trend", "region", "sold", "rate"], onSort: renderTracked });
  rows.sort((a, b) => (a.name || "").localeCompare(b.name || "") || a.itemId - b.itemId);
  sortRows(rows, state.sorts.tracked, {
    name: entry => entry.name || `Item #${entry.itemId}`, note: entry => entry.note || null, realm: entry => entry.realmMarketValue,
    trend: entry => entry.trendChange, d24: entry => entry.change24h, min: entry => entry.realmMinBuyout, region: entry => entry.regionMarketValue, sold: entry => entry.soldPerDay, rate: entry => entry.saleRate
  });
  for (const entry of rows) {
    const row = node("tr");
    const name = node("td");
    name.append(marketItemCell(entry));
    row.append(name, node("td", "lot-note", entry.note || ""), amountCell(entry.realmMarketValue), amountCell(entry.realmMinBuyout),
      node("td", "numeric", percent(entry.change24h, 1)), trendCell(entry),
      amountCell(entry.regionMarketValue), ...salesCells(entry));
    table.tBodies[0].append(row);
  }
  $("tracked-table").replaceChildren(table);
}

async function changeWhitelist(pending, error, container) {
  for (const control of container.querySelectorAll("button, input")) control.disabled = true;
  try {
    const response = await pending;
    if (!response.ok) {
      const body = await response.json().catch(() => null);
      throw new Error(body?.error || "Could not save. Check database connectivity and retry.");
    }
    error.textContent = "";
    await loadWhitelist();
    return true;
  } catch (failure) {
    error.textContent = failure.message;
    return false;
  } finally {
    for (const control of container.querySelectorAll("button, input")) control.disabled = false;
  }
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
    const sort = state.sorts.trades;
    const data = await request(`/api/trades?days=${$("days").value}&kind=${$("kind").value}&character=${encodeURIComponent(state.character)}&page=${state.page}&sort=${sort.key}&dir=${sort.dir}`);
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
    const table = createTable(["Event", "Item / type", "Character / source", "Quantity", "Unit price", "Amount", "When"],
      { name: "trades", keys: ["kind", "item", "character", "quantity", "price", "amount", "when"], onSort: () => { state.page = 1; loadTrades(); } });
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
  loadTrading();
  if (state.tab === "trading") loadTrades();
});
$("search").addEventListener("input", renderInventory);
let untrackedSearchTimer;
$("tracked-search").addEventListener("input", () => {
  if (state.trackedMode === "tracked") { renderTracked(); return; }
  clearTimeout(untrackedSearchTimer);
  untrackedSearchTimer = setTimeout(() => { state.untrackedPage = 1; loadUntracked(); }, 300);
});
$("tracked-mode").addEventListener("click", () => setTrackedMode("tracked"));
$("untracked-mode").addEventListener("click", () => setTrackedMode("untracked"));
$("untracked-prev").addEventListener("click", () => { state.untrackedPage = Math.max(1, state.untrackedPage - 1); loadUntracked(); });
$("untracked-next").addEventListener("click", () => { state.untrackedPage++; loadUntracked(); });
$("tracked-add").addEventListener("submit", async event => {
  event.preventDefault();
  const itemId = Number($("tracked-id").value);
  if (!Number.isSafeInteger(itemId) || itemId < 1 || itemId > 2147483647) { $("tracked-error").textContent = "Enter a valid item ID."; return; }
  const note = $("tracked-note").value.trim();
  const saved = await changeWhitelist(fetch(`/api/whitelist/items/${itemId}`, { method: "PUT", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ note: note || null }) }), $("tracked-error"), $("tracked-add"));
  if (saved) $("tracked-add").reset();
});
$("items-mode").addEventListener("click", () => { state.mode = "items"; renderInventory(); });
$("locations-mode").addEventListener("click", () => { state.mode = "locations"; renderInventory(); });
for (const id of ["days", "kind"]) $(id).addEventListener("change", () => { state.page = 1; loadTrades(); });
$("prev").addEventListener("click", () => { state.page = Math.max(1, state.page - 1); loadTrades(); });
$("next").addEventListener("click", () => { state.page++; loadTrades(); });
$("close-dialog").addEventListener("click", () => $("item-dialog").close());
$("item-dialog").addEventListener("close", () => { $("detail-history").dataset.itemId = ""; });
$("item-dialog").addEventListener("click", event => { if (event.target === $("item-dialog")) $("item-dialog").close(); });
window.addEventListener("hashchange", route);
let reserveTimer;
$("trading-reserve").value = localStorage.getItem("gilded.reserveGold") ?? "150";
$("trading-reserve").addEventListener("input", () => {
  localStorage.setItem("gilded.reserveGold", $("trading-reserve").value);
  clearTimeout(reserveTimer);
  reserveTimer = setTimeout(loadTrading, 300);
});
for (const name of ["buy", "watch", "all"]) $(`signal-${name}`).addEventListener("click", () => { state.signalFilter = name; renderTrading(); });
route();
refresh();

