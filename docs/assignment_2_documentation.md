# Assignment 2 Documentation

## 1. Dataset Preparation, Exploratory Data Analysis & Visualization

**Objective:** Use a dataset containing at least 1,000 records, generate or collect data, perform data cleaning and validation, analyze the data, and create at least two visualizations.

Since real historical booking data from LEMS is unavailable, a synthetic dataset was generated to simulate equipment demand and booking activity under realistic academic conditions.

### Synthetic Data Generation

The dataset simulates equipment usage over the period from **2024-09-01 to 2026-08-31**, containing 730 days and 5,110 aggregated observations (7 equipment types × 730 days).

The simulation includes:
- **Equipment inventory:** 7 equipment types and 25 simulated physical units, using the same inventory prefixes as LEMS.
- **Demand generation:** Daily demand is calculated based on equipment-specific base demand, day of the week, academic periods, proximity to deadlines, long-term growth, and random factors.
- **Demand distribution:** A Negative Binomial Distribution generates integer request counts, accounting for variability in demand.
- **Booking simulation:** Requests are generated for one-hour time slots between 08:00 and 20:00. Their creation time must precede the requested slot and cannot exceed 60 days in advance.
- **Equipment availability:** Requests are allocated to available physical units of the corresponding equipment type. If no unit is available, the request is recorded as rejected.
- **Maintenance simulation:** Multiple-day equipment maintenance periods are simulated to represent temporary inventory unavailability.

The academic calendar follows a simplified, repeated academic-year scenario. Examination periods and deadline effects vary depending on the equipment type.

### Data Preparation & Validation

After generating the synthetic dataset, data preparation and validation are performed to ensure consistency, completeness, and suitability for machine learning.

The preparation process includes:

1. **Duplicate Removal:** Identify and remove exact duplicate records.
2. **Data Validation:** Detect and reject incomplete or inconsistent records.
3. **Constraint Validation:** Verify booking time slots, equipment availability, and physical device allocation constraints.
4. **Data Aggregation:** Aggregate booking information by requested date and equipment type to obtain daily demand observations.
5. **Zero-Demand Handling:** Retain dates with no requests to ensure that periods without demand are represented in the dataset.

The resulting dataset is structured around daily equipment demand and serves as input for subsequent machine learning experiments.

No synthetic events are inserted into the actual LEMS application database. The simulated physical units are used exclusively for dataset generation and do not automatically modify the application's inventory.

### Data Visualization

Two visualizations are created to present the main characteristics of the dataset:

1. **Daily Equipment Demand Over Time:** Shows changes in equipment demand throughout the simulated period and helps identify seasonal patterns, academic peaks, and demand fluctuations.
2. **Equipment Demand Distribution:** Compares demand across equipment types to identify the most frequently requested categories and differences in usage.

![HeatMap](../docs/assets/demand_heatmap.png)

![OverTime](../docs/assets/demand_over_time.png)

![Capacity](../docs/assets/demand_vs_capacity.png)

### Description of Analytical Visualizations

- **`demand_over_time.png`** — illustrates the average number of daily requests (*daily requests*) for each equipment type. The data is aggregated by complete calendar weeks, allowing the identification of weekly and seasonal demand fluctuations.

- **`demand_heatmap.png`** — a heatmap showing the average daily demand (*mean daily demand*) across equipment types and days of the week. It helps identify which days have the highest demand for specific equipment categories.

- **`demand_vs_capacity.png`** — compares the average daily available capacity (*capacity*) with demand for each equipment type. Additionally, it shows the number of days with unmet demand, divided into two categories: insufficient overall daily capacity (*daily capacity shortages*) and time-slot conflicts (*slot conflicts*).

## 2. ML Model Implementation, Comparison & Evaluation

**Objective:** Implement and train at least two machine learning algorithms, compare their performance using appropriate evaluation metrics (e.g., Accuracy, F1-score, MAE, RMSE, R²), and identify the most suitable model for the given prediction task.

### Selected Models

To address the task of forecasting total equipment demand (`total_demand`), we selected and optimized two complementary architectures:

1. **Random Forest Regressor**
   * **Rationale for selection:** A non-linear ensemble method that is robust to multicollinearity and outliers. It is well suited to tabular data with pronounced seasonal patterns.
   * **Optimization performed:** A systematic **GridSearchCV** search with 3-fold cross-validation was used to identify the optimal hyperparameters. The optimized parameters included tree depth (`max_depth`), the minimum number of samples required to split a node (`min_samples_split`), the number of trees (`n_estimators`), and the feature selection strategy (`max_features`). This helped reduce overfitting and improve the model's generalization ability.

2. **Sequential MLP Neural Network**
   * **Rationale for selection:** A fully connected neural network capable of identifying complex hidden interactions between features through the use of non-linear activation functions.
   * **Optimizations performed:**
     * A deep architecture with progressively narrower layers was developed (256 → 128 → 64 → 32 → 1).
     * Batch normalization layers (`BatchNormalization`) were integrated to accelerate convergence, while `Dropout` regularization (ranging from 0.1 to 0.3) was used to prevent overfitting.
     * The dynamic learning rate scheduler `ReduceLROnPlateau` was applied to automatically reduce the learning rate when the loss stopped improving. Additionally, `EarlyStopping` was used to stop training when no further improvement was observed and restore the best model weights.

### Metrics Used

The performance of the regression models is evaluated using a standard set of metrics. Each metric has practical value for equipment inventory planning:

* **Mean Absolute Error (MAE):**
  * *What it measures:* The average absolute difference between the predicted and actual demand, expressed in the number of equipment units.
  * *Why it was selected:* This metric is linear and easy for LEMS administrators to interpret (e.g., an average prediction error of approximately 3 equipment units).

* **Root Mean Squared Error (RMSE):**
  * *What it measures:* The square root of the average squared prediction errors. It penalizes large individual errors more heavily than MAE.
  * *Why it was selected:* It helps identify situations in which the model makes significant errors on peak-demand days (e.g., during deadlines), which could lead to problems with inventory planning.

* **R-squared (R² Score) — Coefficient of Determination:**
  * *What it measures:* The proportion of the variance in the target variable explained by the model's features (ranging from \(-\infty\) to \(1.0\)).
  * *Why it was selected:* It indicates how much better the model performs compared to a simple baseline that always predicts the mean demand.

* **Mean Absolute Percentage Error (MAPE):**
  * *What it measures:* The average percentage difference between predicted and actual values.
  * *Why it was selected:* It reflects the relative prediction error. We applied a masking condition (`y_true != 0`) to exclude days with zero actual demand, thereby preventing division by zero.

### Models Comparison 

| Model          | MAE    | RMSE   | R2 Score | MAPE (%) |
|----------------|--------|--------|----------|----------|
| Random Forest  | 3.3106 | 5.7653 | 0.8026   | 55.3204  |
| Neural Network | 3.2827 | 5.6617 | 0.8096   | 50.4632  |

### Files

- `ml.ipynb` — Jupyter Notebook used for model training and evaluation.
- `models/` — Directory containing the trained models.

## 3. 

...

## 4.

...
