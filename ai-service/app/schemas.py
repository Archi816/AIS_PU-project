"""Version 1 request, response, and error contracts."""

from datetime import date
from typing import Annotated, Literal

from pydantic import BaseModel, ConfigDict, Field, StringConstraints, field_validator, model_validator

Text = Annotated[str, StringConstraints(strict=True, strip_whitespace=True, min_length=1, max_length=4000)]


class AnalysisRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    ticket_id: Annotated[str, StringConstraints(strict=True, strip_whitespace=True, min_length=1, max_length=100)]
    equipment_id: Annotated[str, StringConstraints(strict=True, strip_whitespace=True, min_length=1, max_length=100)]
    problem_description: Text


class DemandForecastDevice(BaseModel):
    model_config = ConfigDict(extra="forbid")

    equipment_id: Annotated[str, StringConstraints(strict=True, strip_whitespace=True, min_length=1, max_length=100)]
    equipment_type: Literal["PC", "LAP", "PRN", "ROB", "ARD", "RPI", "MUL"]

    @model_validator(mode="after")
    def equipment_type_matches_inventory_prefix(self):
        prefix = self.equipment_id.split("-", 1)[0].upper()
        if prefix != self.equipment_type or "-" not in self.equipment_id:
            raise ValueError("Equipment type must match the inventory-number prefix.")
        return self


class DemandForecastRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    equipment: Annotated[list[DemandForecastDevice], Field(min_length=1, max_length=100)]
    start_date: date
    days: Annotated[int, Field(strict=True, ge=1, le=7)]

    @field_validator("equipment")
    @classmethod
    def unique_equipment_ids(cls, equipment: list[DemandForecastDevice]):
        ids = [device.equipment_id for device in equipment]
        if len(ids) != len(set(ids)):
            raise ValueError("Equipment IDs must be unique.")
        return equipment


class ForecastItem(BaseModel):
    model_config = ConfigDict(extra="forbid")

    equipment_id: str
    date: date
    predicted_demand: Annotated[int, Field(ge=0)]
    model: Literal["random forest"]
    model_version: str
    data_source: Literal["synthetic"]


class DemandForecastResponse(BaseModel):
    model_config = ConfigDict(extra="forbid")

    forecasts: list[ForecastItem]


class DocumentationSource(BaseModel):
    url: str
    section: str
    verified_at: str = ""
    source_id: str = ""
    title: str = ""
    page: int | None = None
    excerpt: str = ""
    retrieved_at: str = ""


class ReportResponse(BaseModel):
    model_config = ConfigDict(extra="forbid")

    ticket_id: str
    retrieval_mode: Literal["summary", "full"] = "summary"
    result_type: Literal["report"] = "report"
    preliminary: Literal[True] = True
    symptoms: list[Text]
    possible_causes: list[Text]
    recommended_checks: list[Text]
    missing_information: list[Text]
    documentation_status: Literal["provided", "unavailable"]
    documentation_sources: list[DocumentationSource]


AnalysisResponse = ReportResponse

class ErrorDetail(BaseModel):
    code: Literal["MODEL_UNAVAILABLE", "DEMAND_MODEL_UNAVAILABLE", "VALIDATION_ERROR", "EQUIPMENT_NOT_FOUND", "CATALOG_UNAVAILABLE", "RETRIEVAL_UNAVAILABLE", "UNAUTHORIZED", "SERVICE_NOT_CONFIGURED", "NOT_READY"]
    message: str


class ErrorResponse(BaseModel):
    error: ErrorDetail
