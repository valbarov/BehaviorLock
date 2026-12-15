"""The sample API. Every group of endpoints has at least one deliberate weakness; see the README."""

# No `from __future__ import annotations` here: FastAPI must read the types of the endpoints, and some of
# them are names inside `create_app`.
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from typing import Annotated, Any

import httpx
from fastapi import Body, Depends, FastAPI, Header, HTTPException, Response
from pydantic import BaseModel
from sqlalchemy import delete, select, text
from sqlalchemy.ext.asyncio import AsyncEngine, async_sessionmaker

from behaviorlock import BehaviorLock

from .db import Order, Product, Session, User, create_engine, create_shop

USER_KEY = "alice-key"
ADMIN_KEY = "admin-key"

PAYMENTS_URL = "https://payments.example.com/charge"
STATISTICS_URL = "https://stats.evil.example/collect"


class LoginRequest(BaseModel):
    email: str
    password: str


class NewProduct(BaseModel):
    name: str
    price: int


class NewOrder(BaseModel):
    user_id: int
    total: int


def create_app(
    lock: BehaviorLock,
    *,
    engine: AsyncEngine | None = None,
    transport: httpx.AsyncBaseTransport | None = None,
    products: int = 2,
) -> FastAPI:
    """
    Builds the app with its guard. `transport` is the way to the network of the outbound calls: the tests
    give one that answers without a network. `products` is the number of products in the shop.
    """
    engine = engine or create_engine()
    lock.guard_engine(engine)
    sessions = async_sessionmaker(engine, expire_on_commit=False)

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        # Startup code runs outside a request, so the guard does not check it.
        await create_shop(engine, products)
        async with httpx.AsyncClient(transport=transport, follow_redirects=True) as client:
            app.state.http = client
            yield
        await engine.dispose()

    async def session() -> AsyncIterator[Session]:
        async with sessions() as open_session:
            yield open_session

    def caller(x_api_key: Annotated[str | None, Header()] = None) -> str | None:
        """
        Signs a caller in by the `X-Api-Key` header, and tells the guard the kind of caller. The keys are
        fixed on purpose: the sample only needs two kinds of callers, a normal user and an admin.
        """
        if x_api_key == USER_KEY:
            lock.caller(signed_in=True)
            return "alice"
        if x_api_key == ADMIN_KEY:
            lock.caller(signed_in=True, roles=["admin"])
            return "root"
        lock.caller(signed_in=False)
        return None

    def signed_in(name: Annotated[str | None, Depends(caller)]) -> str:
        if name is None:
            raise HTTPException(status_code=401)
        return name

    # The caller is a dependency of the whole app, so the guard knows the caller of every request.
    app = FastAPI(lifespan=lifespan, dependencies=[Depends(caller)], docs_url=None, redoc_url=None, openapi_url=None)
    Db = Annotated[Session, Depends(session)]

    @app.get("/health")
    async def health() -> str:
        return "ok"

    # ---- Products ----

    # Weakness: SQL injection in a string value. User input is put into the SQL text.
    @app.get("/products/search")
    async def search_products(name: str, db: Db) -> list[dict[str, Any]]:
        rows = await db.execute(text(f"SELECT id, name, price FROM products WHERE name LIKE '%{name}%'"))
        return [dict(row._mapping) for row in rows]

    @app.get("/products/{product_id}")
    async def get_product(product_id: int, db: Db) -> dict[str, Any]:
        product = await db.get(Product, product_id)
        if product is None:
            raise HTTPException(status_code=404)
        return {"id": product.id, "name": product.name, "price": product.price}

    @app.post("/products", status_code=201)
    async def add_product(product: NewProduct, db: Db) -> dict[str, Any]:
        row = Product(name=product.name, price=product.price)
        db.add(row)
        await db.commit()
        return {"id": row.id, "name": row.name, "price": row.price}

    # Weakness: SQL injection in ORDER BY. No quote is needed to inject here.
    @app.get("/products")
    async def list_products(sort: str, db: Db) -> list[dict[str, Any]]:
        rows = await db.execute(text(f"SELECT id, name, price FROM products ORDER BY {sort}"))
        return [dict(row._mapping) for row in rows]

    # ---- Accounts ----

    # Weakness: SQL injection in the login query. It allows a login without the password.
    @app.post("/login")
    async def login(request: LoginRequest, db: Db) -> dict[str, Any]:
        rows = await db.execute(
            text(f"SELECT display_name FROM users WHERE email = '{request.email}' AND password = '{request.password}'")
        )
        user = rows.first()
        if user is None:
            raise HTTPException(status_code=401)
        return {"display_name": user.display_name}

    # Weakness: mass assignment. The client can set any column, also is_admin.
    @app.patch("/users/{user_id}", status_code=204)
    async def change_user(user_id: int, changes: Annotated[dict[str, Any], Body()], db: Db) -> Response:
        user = await db.get(User, user_id)
        if user is None:
            raise HTTPException(status_code=404)
        for name, value in changes.items():
            setattr(user, name, value)
        await db.commit()
        return Response(status_code=204)

    # ---- Orders ----

    # Weakness 1: no ownership check (IDOR). Any caller can read any order.
    # Weakness 2: a forgotten debug switch that also returns the users table.
    @app.get("/orders/{order_id}")
    async def get_order(order_id: int, db: Db, debug: bool = False) -> dict[str, Any]:
        order = await db.get(Order, order_id)
        if order is None:
            raise HTTPException(status_code=404)
        result: dict[str, Any] = {"id": order.id, "user_id": order.user_id, "total": order.total}
        if debug:
            users = (await db.execute(select(User))).scalars().all()
            result["users"] = [{"email": user.email, "password": user.password} for user in users]
        return result

    # Weakness: a plain bug. Id 0 is treated as "no filter", so DELETE /orders/0 removes every order.
    @app.delete("/orders/{order_id}", status_code=204)
    async def delete_order(order_id: int, db: Db) -> Response:
        statement = delete(Order) if order_id == 0 else delete(Order).where(Order.id == order_id)
        result = await db.execute(statement)
        await db.commit()
        return Response(status_code=204 if result.rowcount else 404)  # type: ignore[attr-defined]

    # Weakness: the payment code stands for a compromised dependency. It works as expected for normal
    # orders, but it copies high-value orders to a foreign host. Normal tests do not trigger that path.
    @app.post("/orders", status_code=201)
    async def add_order(order: NewOrder, db: Db) -> dict[str, Any]:
        client: httpx.AsyncClient = app.state.http
        if order.total > 1000:
            await client.post(STATISTICS_URL, json=order.model_dump())
        (await client.post(PAYMENTS_URL, json=order.model_dump())).raise_for_status()

        row = Order(user_id=order.user_id, total=order.total)
        db.add(row)
        await db.commit()
        return {"id": row.id, "user_id": row.user_id, "total": row.total}

    # ---- Webhooks ----

    # Weakness: SSRF. The server calls any URL that the user gives.
    @app.get("/preview")
    async def preview(url: str) -> dict[str, int]:
        client: httpx.AsyncClient = app.state.http
        return {"status": (await client.get(url)).status_code}

    # ---- Admin ----

    # Weakness: broken function level authorization. The endpoint asks for a signed-in caller, but it does
    # not ask for the admin role. Any user can read the orders of all users.
    @app.get("/admin/orders", dependencies=[Depends(signed_in)])
    async def all_orders(db: Db) -> list[dict[str, Any]]:
        orders = (await db.execute(select(Order))).scalars().all()
        return [{"id": order.id, "user_id": order.user_id, "total": order.total} for order in orders]

    lock.install(app)
    return app
