"""Exploratory analysis of the generated daily demand."""
import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import pandas as pd

from common import DATA, FIGURES


def save(fig, name):
    fig.tight_layout()
    fig.savefig(FIGURES / name, dpi=150, bbox_inches="tight")
    plt.close(fig)


def demand_over_time(daily):
    per_day = daily.pivot(index="date", columns="equipment_type", values="total_demand")
    weeks = per_day.resample("W")
    weekly = weeks.mean().loc[weeks.size().eq(7)]
    fig, ax = plt.subplots(figsize=(12, 5))
    weekly.plot(ax=ax, linewidth=1.4)
    ax.set(title="Synthetic demand over time (weekly mean)", xlabel="Date",
           ylabel="Mean daily requests")
    ax.legend(title="Equipment type", ncol=4, loc="upper center", bbox_to_anchor=(0.5, -0.18))
    ax.grid(alpha=0.2)
    save(fig, "demand_over_time.png")


def demand_heatmap(daily):
    table = daily.pivot_table(index="equipment_type", columns="day_of_week",
                              values="total_demand", aggfunc="mean").reindex(columns=range(7))
    fig, ax = plt.subplots(figsize=(9, 4.8))
    image = ax.imshow(table, cmap="YlGnBu", aspect="auto")
    ax.set_xticks(range(7), ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"])
    ax.set_yticks(range(len(table)), table.index)
    for i in range(len(table)):
        for j in range(7):
            value = table.iloc[i, j]
            ax.text(j, i, f"{value:.1f}", ha="center", va="center",
                    color="white" if value > table.max().max() * 0.55 else "black")
    ax.set(title="Synthetic demand by equipment and weekday", xlabel="Weekday")
    fig.colorbar(image, ax=ax, label="Mean daily requests")
    save(fig, "demand_heatmap.png")


def demand_vs_capacity(daily):
    summary = daily.groupby("equipment_type")[["total_demand", "capacity_slots"]].mean()
    capacity_shortage = daily["total_demand"] > daily["capacity_slots"]
    shortage_days = daily.assign(
        capacity_shortage=capacity_shortage,
        slot_conflict_only=(daily["rejected_count"] > 0) & ~capacity_shortage,
    ).groupby("equipment_type")[["capacity_shortage", "slot_conflict_only"]].sum()
    fig, axes = plt.subplots(1, 2, figsize=(12, 5))
    summary.rename(columns={"total_demand": "Demand", "capacity_slots": "Capacity"}).plot.bar(
        ax=axes[0], color=["#277da1", "#b9c7d5"], rot=0)
    axes[0].set(title="Average daily demand and capacity", xlabel="Equipment type",
                ylabel="Requests / hour slots")
    shortage_days.rename(columns={
        "capacity_shortage": "Demand > daily capacity",
        "slot_conflict_only": "Rejected, despite enough daily slots",
    }).plot.bar(ax=axes[1], stacked=True, color=["#e76f51", "#f4a261"], rot=0)
    axes[1].set(title="Days with unmet demand", xlabel="Equipment type", ylabel="Days")
    for ax in axes:
        ax.grid(axis="y", alpha=0.2)
        ax.legend(fontsize=8)
    save(fig, "demand_vs_capacity.png")


def main():
    daily = pd.read_csv(DATA / "daily_demand.csv", parse_dates=["date"])
    FIGURES.mkdir(exist_ok=True)
    demand_over_time(daily)
    demand_heatmap(daily)
    demand_vs_capacity(daily)
    print(f"Saved three figures in {FIGURES}.")


if __name__ == "__main__":
    main()
