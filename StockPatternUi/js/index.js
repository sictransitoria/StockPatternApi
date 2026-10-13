// Index JavaScript file

$(document).ready(function () {
  if (!$("#modalStockDetails").length) {
    console.error("Element with ID 'modalStockDetails' not found in DOM");
    return;
  }

  getAllSetups(baseURL);

  // Sortable headers (Date, Signal): click toggles asc/desc; default Date desc, then Signal.
  $(document).on("click", "th.sortable", function () {
    const key = $(this).data("sort");
    if (setupSort.key === key) setupSort.dir = setupSort.dir === "desc" ? "asc" : "desc";
    else { setupSort.key = key; setupSort.dir = key === "date" ? "desc" : "asc"; }
    renderSetups();
  });

  $(document).on("click", "#stockSetupTableBody tr", function () {
    const rowData = {
      ticker: $(this).children().eq(0).text(),
      date: $(this).children().eq(1).text(),
      stockSetupId: parseInt(
        $(this)
          .attr("class")
          .match(/stockSetupID_(\d+)/)[1]
      ),
    };
    $("#modalStockDetails").text(`Did you trade ticker ${rowData.ticker} on ${rowData.date}?`);
    $("#priceSoldAtInput").val("");
    $("#soldSelect").val("");
    $("#confirmModal").modal("show");
    $("#saveButton")
      .off("click")
      .on("click", function () {
        const sold = $("#soldSelect").val();
        if (!sold) {
          alert("Please select Yes or No.");
          return;
        }
        const dataToSave = {
          StockSetupId: rowData.stockSetupId,
          IsActive: sold === "yes" ? true : false,
          IsFalsePositive: $("#falsePositiveCheck").is(":checked")
        };
        if (sold === "yes") {
          const priceSoldAt = $("#priceSoldAtInput").val();
          if (!priceSoldAt || isNaN(priceSoldAt) || parseFloat(priceSoldAt) <= 0) {
            alert("Please enter a valid price greater than 0.");
            return;
          }
          dataToSave.PriceSoldAt = parseFloat(priceSoldAt).toFixed(2);
        }

        let selectedFalsePositive = $("#falsePositiveCheck").is(":checked");

        $.ajax({
          url: baseURL + "/api/Stock/saveToFinalResults",
          type: "POST",
          contentType: "application/json",
          data: JSON.stringify(dataToSave),
          success: function (response) {
            $(".loader-container").removeClass("d-none");
            if (sold === "no" && selectedFalsePositive) {
              alert(`Data Saved Successfully! You labeled ${rowData.ticker} as a false positive.`);
            }
            else if (sold === "no") {
              alert(`Data Saved Successfully! You did not trade ticker ${rowData.ticker}.`);
            }
            else {
              alert(`Data Saved Successfully! You sold ticker ${rowData.ticker} at ${dataToSave.PriceSoldAt}.`);
            }
            $("#confirmModal").modal("hide");
            setTimeout(() => {
              location.reload();
            }, 500);
          },
          error: function (xhr) {
            console.error("Error details:", xhr);
            if (xhr.status === 404) {
              alert("Stock setup not found.");
            }
            else if (xhr.status === 400) {
              alert("Invalid data: " + xhr.responseText);
            }
            else {
              alert("Error saving data: " + xhr.responseText);
            }
          },
          complete: function () {
            $(".loader-container").addClass("d-none");
          },
        });
      });
  });
  $("#soldSelect").on("change", function () {
    const priceInputContainer = $("#priceInputContainer");
    const falsePositiveDiv = $("#falsePositiveDiv");
    falsePositiveDiv.css("display", this.value === "no" ? "block" : "none");
    priceInputContainer.css("display", this.value === "yes" ? "block" : "none");
  });
  $("#getStockSetups").on("click", function () {
    $("#getStockSetupsLoader").show();
    $.ajax({
      url: baseURL + "/api/Stock/getStockSetups",
      type: "GET",
      success: function (response) {
        console.log("Stock setups retrieved:", response);
        getAllSetups(baseURL);
      },
      error: function (error) {
        if (error.status === 404) {
          alert("No setups found! Your algorithm might need some tuning.");
        }
        console.error("Error details:", error);
      },
      complete: function () {
        $("#getStockSetupsLoader").hide();
      },
    });
  });
});

function updateEmptyState(rowCount) {
  const emptyState = $("#emptyState");
  const tableContainer = $("#table-container");
  if (rowCount === 0) {
    emptyState.removeClass("d-none");
    tableContainer.addClass("d-none");
  } else {
    emptyState.addClass("d-none");
    tableContainer.removeClass("d-none");
  }
}

// Status color: Setup = green (below entry), Triggered = amber (close >= entry). Close >= target rows are filtered server-side.
function setupStatus(item) {
  const close = Number(item.close), entry = Number(item.breakoutPrice);
  if (close >= entry)
    return { label: "Triggered", badge: "bg-warning text-dark", row: "table-warning", tip: "Close is through entry" };
  return { label: "Setup", badge: "bg-success", row: "table-success", tip: "Below entry - waiting for breakout" };
}

// Sort state + cached data for the setups table.
let setupData = [];
const setupSort = { key: "date", dir: "desc" };

function setupDay(item) {
  const d = new Date(item.date);
  return new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
}
function setupSignalKey(item) {
  return (setupStatus(item).label + " " + (item.signal || "")).toLowerCase();
}
// Pinned: A+ Falling Wedge signal (e.g. "A+ Falling Wedge Triggered") whose status is Triggered. Always on top.
function isPinnedSetup(item) {
  return /^A\+ Falling Wedge/i.test(String(item.signal || "")) && setupStatus(item).label === "Triggered";
}
function compareSetups(a, b) {
  const pin = (isPinnedSetup(b) ? 1 : 0) - (isPinnedSetup(a) ? 1 : 0);
  if (pin) return pin;
  const byDate = setupDay(a) - setupDay(b);
  const bySignal = setupSignalKey(a).localeCompare(setupSignalKey(b));
  const byTime = new Date(a.date) - new Date(b.date);
  const m = setupSort.dir === "desc" ? -1 : 1;
  if (setupSort.key === "signal") return m * bySignal || -byDate || -byTime;
  return m * byDate || bySignal || m * byTime;
}

function renderSetups() {
  const items = setupData.filter(function (item) { return !item.isFinalized; }).sort(compareSetups);
  let rows = "";
  $.each(items, function (index, item) {
    const dateStr = new Date(item.date).toLocaleString();
    const st = setupStatus(item);
    rows += "<tr class='stockSetupID_" + item.id + " " + st.row + "' title='" + st.tip + "'>";
    rows += "<td class='ticker-cell'>" + item.ticker + "</td>";
    rows += "<td>" + dateStr + "</td>";
    rows += "<td class='text-end'>" + Number(item.riskPerShare).toFixed(2) + "</td>";
    rows += "<td class='text-end'>" + Number(item.rewardPerShare).toFixed(2) + "</td>";
    rows += "<td class='text-end rr-cell'><strong>" + Number(item.rewardToRisk).toFixed(2) + "</strong></td>";
    rows += "<td class='text-end'>" + Number(item.takeProfit).toFixed(2) + "</td>";
    rows += "<td class='text-end'>" + Number(item.stopLoss).toFixed(2) + "</td>";
    rows += "<td><span class='badge " + st.badge + " me-1'>" + st.label + "</span>" + (String(item.signal).startsWith("Coil & Go") ? "<span class='badge bg-info text-dark me-1'>Coil &amp; Go</span>" : "") + item.signal + "</td>";
    rows += "</tr>";
  });
  $("#stockSetupTableBody").html(rows);
  $("th.sortable .sort-ind").text("");
  $("th.sortable[data-sort='" + setupSort.key + "'] .sort-ind").text(setupSort.dir === "desc" ? "\u25BC" : "\u25B2");

  const rowCount = items.length;
  console.log("Total Setups: " + rowCount);
  document.getElementById("setupCount").innerText = rowCount;
  updateEmptyState(rowCount);
}

function getAllSetups(baseURL) {
  const webMethod = baseURL + "/api/Stock/getAllExistingSetups";
  $("#getStockSetupsLoader").show();
  $.ajax({
    type: "GET",
    url: webMethod,
    contentType: "application/json; charset=utf-8",
    success: function (data) {
      setupData = data || [];
      renderSetups();
    },
    error: function (xhr) {
      if (xhr.status === 404) {
        console.log("No setups found (404)");
        $("#setupCount").text("0");
        $("#stockSetupTableBody").html("");
        updateEmptyState(0);
      }
      else {
        console.error("Processing Error:", xhr.status, xhr.responseText);
      }
    },
    complete: function () {
      $("#getStockSetupsLoader").hide();
    },
  });
}
